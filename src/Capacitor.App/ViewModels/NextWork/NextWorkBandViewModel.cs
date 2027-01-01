using System.Reactive;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.NextWork;

/// <summary>The launcher's quick start: what the web dashboard would have the viewer do next (who waits on them, then
/// the top picks from their own work), and the rest of their work folded under it, read from the same server snapshot
/// and grouped by the same rules. It lists only what the viewer can start from here; tracker chores, quiet items and
/// the overview stay on the dashboard. Pressing a row fills the
/// composer, so the launch is the composer's own; ▶ starts an agent through the server's next-work launch, which
/// claims the loose end and attaches the work item as the web does. Shown while the server has next work.
/// While the pointer or focus is inside, a refreshed snapshot waits, so a row never moves
/// under the viewer.</summary>
public sealed class NextWorkBandViewModel : ReactiveObject, IDisposable {
    /// <summary>Rows the list holds: everyone waiting on the viewer, then the picks, up to this many.</summary>
    public const int MaxRows = 6;

    /// <summary>Rows "More to do" holds; past this the dashboard has the rest.</summary>
    public const int MaxMoreRows = 20;

    readonly INextWorkApi _api;
    readonly TimeProvider _time;
    readonly NextWorkSeenStore? _seen;
    readonly Action<string>? _openUrl;
    readonly Action<string>? _openSession;
    readonly Action<string>? _notify;
    readonly Action<string>? _launched;
    readonly string? _localDaemon;
    readonly bool _canLaunch;
    readonly Func<bool> _enabled;
    readonly Func<NextWorkFill, Func<bool>, Task>? _fill;
    readonly Func<string, Task<string?>>? _localCheckout;
    readonly Func<string?>? _preferredVendor;
    readonly Action? _forgetPick;

    NextWorkSnapshot? _snapshot;
    NextWorkSnapshot? _held;
    IReadOnlySet<string>? _previousKeys;
    bool _seenLoaded;
    bool _seenSaved;
    string? _filledKey;
    int _pins;
    int _refreshing;
    IDisposable? _refreshes;
    IDisposable? _lane;
    ServerLaneState? _laneState;
    string? _account;
    IDisposable? _signIns;
    int _generation;
    int _readGeneration;
    bool _readAgain;

    bool _unavailable;
    bool _loaded;
    bool _failed;
    IReadOnlyList<NextWorkCardViewModel> _cards = [];
    IReadOnlyList<NextWorkCardViewModel> _moreCards = [];
    bool _moreExpanded;
    int _elsewhere;

    public NextWorkBandViewModel(INextWorkApi api, TimeProvider time, NextWorkSeenStore? seen = null,
            Action<string>? openUrl = null, Action<string>? openSession = null, Action<string>? notify = null,
            Action<string>? launched = null, string? localDaemon = null, bool canLaunch = true, Func<bool>? enabled = null,
            Func<NextWorkFill, Func<bool>, Task>? fill = null, Func<string, Task<string?>>? localCheckout = null,
            Func<string?>? preferredVendor = null, Action? forgetPick = null) {
        _api             = api;
        _time            = time;
        _seen            = seen;
        _openUrl         = openUrl;
        _openSession     = openSession;
        _notify          = notify;
        _launched        = launched;
        _localDaemon     = localDaemon;
        _canLaunch       = canLaunch;
        _enabled         = enabled ?? (() => true);
        _fill            = fill;
        _localCheckout   = localCheckout;
        _preferredVendor = preferredVendor;
        _forgetPick      = forgetPick;

        ToggleMoreCommand = ReactiveCommand.Create(() => { MoreExpanded = !MoreExpanded; });
    }

    /// <summary>The list shows while a server can serve it, loading until its first read, so the launcher keeps
    /// its shape; a server without next work, or no sign-in, hides it.</summary>
    public bool IsAvailable => _enabled() && !_unavailable;

    bool? _serves;
    /// <summary>The server answered a snapshot read, so it can prepare and start next-work launches. Read once even
    /// with the band switched off, since starting from a work item does not depend on the band.</summary>
    public bool ServesLaunches => _serves == true;

    /// <summary>True until the first snapshot arrives.</summary>
    public bool IsLoading => IsAvailable && !_loaded && !_failed;

    public bool Mutating {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>Why the list may be short, for the header's status icon.</summary>
    public string? Note =>
        _failed                           ? "Suggestions couldn't be loaded. They'll retry on the next update."
      : _snapshot is { Partial: true }    ? "Suggestions are still catching up, so this list may be missing items."
      : _snapshot is { Incomplete: true } ? "Some suggestions couldn't be worked out, so this list may be missing items."
      : null;

    public bool HasNote     => Note is not null;
    public bool NoteIsError => _failed;

    public IReadOnlyList<NextWorkCardViewModel> Cards { get => _cards; private set => this.RaiseAndSetIfChanged(ref _cards, value); }

    public bool ShowEmpty => _loaded && _cards.Count == 0 && _moreCards.Count == 0 && !_failed;

    /// <summary>The rest of the viewer's own work, under the picks, folded until asked for.</summary>
    public IReadOnlyList<NextWorkCardViewModel> MoreCards {
        get => _moreCards;
        private set {
            this.RaiseAndSetIfChanged(ref _moreCards, value);
            this.RaisePropertyChanged(nameof(HasMoreCards));
            this.RaisePropertyChanged(nameof(MoreToggleText));
            this.RaisePropertyChanged(nameof(MoreListVisible));
        }
    }

    public bool HasMoreCards => _moreCards.Count > 0;

    /// <summary>Kept across refreshes, so a reload never folds a list the viewer opened.</summary>
    public bool MoreExpanded {
        get => _moreExpanded;
        set {
            this.RaiseAndSetIfChanged(ref _moreExpanded, value);
            this.RaisePropertyChanged(nameof(MoreListVisible));
        }
    }

    public bool MoreListVisible => _moreExpanded && HasMoreCards;
    public string MoreToggleText => $"More to do ({_moreCards.Count})";

    /// <summary>"9 more on the dashboard": what the launcher leaves out (tracker chores and quiet items); null when
    /// nothing is. The window's Open dashboard leads there.</summary>
    public string? ElsewhereText => _elsewhere > 0 ? $"{_elsewhere} more on the dashboard" : null;
    public bool HasElsewhere => _elsewhere > 0;

    public ReactiveCommand<Unit, Unit> ToggleMoreCommand { get; }

    /// <summary>Refreshes on every signal; the caller delivers them on the UI thread.</summary>
    public void WatchRefreshes(IObservable<Unit> signals) {
        _refreshes?.Dispose();
        _refreshes = signals.Subscribe(_ => RefreshInBackground());
    }

    void RefreshInBackground() =>
        RefreshAsync().ContinueWith(static t => Console.Error.WriteLine($"kcap: next-work refresh failed: {t.Exception?.GetBaseException().Message}"), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    /// <summary>Follows the server connection: connecting is when the snapshot first becomes readable, and a sign-out or
    /// another account takes the previous one's rows away, along with any read or pick still running for it. The caller
    /// delivers on the UI thread.</summary>
    public void WatchLane(IObservable<ServerLaneStatus> status) {
        _lane?.Dispose();
        _lane = status.Subscribe(OnLane);
    }

    void OnLane(ServerLaneStatus status) {
        var connected = status.State == ServerLaneState.Connected && _laneState != ServerLaneState.Connected;
        _laneState = status.State;
        if (status.State == ServerLaneState.SignedOut) {
            Retire(unavailable: true);
            return;
        }
        if (status is not { State: ServerLaneState.Connected, Subject: { } subject }) {
            if (connected) RefreshInBackground();
            return;
        }
        var switched = _account is not null && !string.Equals(_account, subject, StringComparison.Ordinal);
        _account = subject;
        if (switched) Retire(unavailable: false);
        if (connected || switched) RefreshInBackground();
    }

    /// <summary>Follows completed sign-ins. The new credentials answer from then on, before the connection has named
    /// their account, so the rows and the picked task go at once, even when the same person signs in again. The caller delivers on the
    /// UI thread.</summary>
    public void WatchSignIns(IObservable<Unit> signIns) {
        _signIns?.Dispose();
        _signIns = signIns.Subscribe(_ => {
            // Rows read from here on are the new account's, so the connection naming it later is no change.
            _account = null;
            Retire(unavailable: false);
            RefreshInBackground();
        });
    }

    /// <summary>Forgets everything read for the account that is gone, a snapshot held under the pointer and the task picked
    /// into the composer included.</summary>
    void Retire(bool unavailable) {
        _generation++;
        _snapshot    = null;
        _held        = null;
        _loaded      = false;
        _failed      = false;
        _unavailable = unavailable;
        Arrange();
        RaiseStatus();
        _forgetPick?.Invoke();
    }

    public void Dispose() {
        _refreshes?.Dispose();
        _lane?.Dispose();
        _signIns?.Dispose();
    }

    // ---- loading ----------------------------------------------------------------------------------------------

    /// <summary>Reads the snapshot. Overlapping calls collapse into the one already running, which reads again if it began
    /// for an account that has since gone.</summary>
    public async Task RefreshAsync() {
        if (!_enabled() && _serves is not null) {
            RaiseStatus();
            return;
        }
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) {
            if (_readGeneration != _generation) _readAgain = true;
            return;
        }
        try {
            do {
                _readAgain = false;
                _readGeneration = _generation;
                await ReadOnceAsync(_readGeneration);
            } while (_readAgain);
        } finally {
            Volatile.Write(ref _refreshing, 0);
        }
    }

    async Task ReadOnceAsync(int generation) {
        var read = await _api.SnapshotAsync(CancellationToken.None);
        if (generation != _generation) return;
        if (read.Kind is NextWorkReadKind.Ready or NextWorkReadKind.Unavailable) _serves = read.Kind == NextWorkReadKind.Ready;
        if (!_enabled()) {
            RaiseStatus();
            return;
        }
        switch (read.Kind) {
            case NextWorkReadKind.Ready when read.Value is { } dto:
                _unavailable = false;
                _failed = false;
                await Accept(NextWorkSnapshot.From(dto), generation);
                break;
            case NextWorkReadKind.SignedOut:
                Retire(unavailable: true);
                break;
            case NextWorkReadKind.Unavailable:
                _unavailable = true;
                break;
            case NextWorkReadKind.Failed:
            default:
                // A failed read keeps what is on screen and says it could not refresh.
                _failed = !_loaded;
                break;
        }
        RaiseStatus();
    }

    async Task Accept(NextWorkSnapshot snapshot, int generation) {
        if (!_seenLoaded && _seen is not null) {
            _seenLoaded = true;
            try { _previousKeys = await _seen.LoadAsync(); }
            catch (Exception ex) { Console.Error.WriteLine($"kcap: next-work seen keys unreadable: {ex.Message}"); }
        }

        if (generation != _generation) return;
        if (_pins > 0 && _loaded) {
            _held = snapshot;
            return;
        }
        Apply(snapshot);
    }

    void Apply(NextWorkSnapshot snapshot) {
        _snapshot = snapshot;
        _loaded   = true;
        Arrange();
        RaiseStatus();
        SaveSeenOnce();
    }

    /// <summary>The keys shown on this visit become the next visit's "previous", once per run, as a page visit does.</summary>
    void SaveSeenOnce() {
        if (_seenSaved || _seen is null || _snapshot is null) return;
        _seenSaved = true;
        var keys = NextWorkLaneLogic.Kept(_snapshot).Select(c => c.TargetKey).ToList();
        _ = _seen.SaveAsync(keys).ContinueWith(t => Console.Error.WriteLine($"kcap: next-work seen keys not saved: {t.Exception?.GetBaseException().Message}"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    void RaiseStatus() {
        this.RaisePropertyChanged(nameof(ServesLaunches));
        this.RaisePropertyChanged(nameof(IsAvailable));
        this.RaisePropertyChanged(nameof(IsLoading));
        this.RaisePropertyChanged(nameof(Note));
        this.RaisePropertyChanged(nameof(HasNote));
        this.RaisePropertyChanged(nameof(NoteIsError));
        this.RaisePropertyChanged(nameof(ShowEmpty));
    }

    // ---- holding still under the pointer ----------------------------------------------------------------------

    public void Pin() => _pins++;

    public void Release() {
        if (_pins == 0) return;
        if (--_pins > 0 || _held is not { } held) return;
        _held = null;
        Apply(held);
    }

    // ---- arranging --------------------------------------------------------------------------------------------

    void Arrange() {
        var now      = _time.GetUtcNow();
        var snapshot = _snapshot ?? NextWorkSnapshot.Empty;
        var focus    = NextWorkFocusLogic.Build(snapshot, now);
        IEnumerable<NextWorkFocusItem> all = [.. focus.Waiting, .. focus.Picks, .. focus.More, .. focus.Notes, .. focus.Quiet];
        var newKeys  = NextWorkLaneLogic.NewKeys(all.SelectMany(i => i.Folded.Prepend(i.Row)), _previousKeys);

        NextWorkCardViewModel Card(NextWorkFocusItem i) =>
            new(this, i, newKeys.Contains(i.Row.TargetKey) || i.Folded.Any(f => newKeys.Contains(f.TargetKey)), snapshot.RepoNames, _canLaunch) {
                IsFilled = string.Equals(i.Row.TargetKey, _filledKey, StringComparison.Ordinal),
            };

        var next = focus.Waiting.Concat(focus.Picks).ToList();
        Cards     = [.. next.Take(MaxRows).Select(Card)];
        MoreCards = [.. next.Skip(MaxRows).Concat(focus.More).Take(MaxMoreRows).Select(Card)];
        _elsewhere = focus.Notes.Count + focus.Quiet.Count + Math.Max(0, next.Count - MaxRows + focus.More.Count - MaxMoreRows);
        this.RaisePropertyChanged(nameof(ElsewhereText));
        this.RaisePropertyChanged(nameof(HasElsewhere));
    }

    // ---- row actions ------------------------------------------------------------------------------------------

    /// <summary>Marks the row whose goal the composer holds; null when the composer moved on from it.</summary>
    public void MarkFilled(string? key) {
        _filledKey = key;
        foreach (var card in Cards.Concat(MoreCards)) card.IsFilled = string.Equals(card.Key, key, StringComparison.Ordinal);
    }

    internal void Open(NextWorkCardViewModel card) {
        if (card.Href is { } href) OpenPath(href);
        else if (NextWorkLaneLogic.RowSessionId(card.Row) is { } session) OpenSession(session);
    }

    void OpenSession(string sessionId) {
        if (_openSession is not null) _openSession(sessionId);
        else OpenPath($"/sessions/{Uri.EscapeDataString(sessionId)}");
    }

    void OpenPath(string pathOrUrl) {
        if (_api.Resolve(pathOrUrl) is { } url) _openUrl?.Invoke(url);
        else _notify?.Invoke("Not signed in to a server");
    }

    /// <summary>A work item or loose end fills the composer with the prompt the server builds for it, in the viewer's
    /// checkout of its repository (this machine's first); a pull request with a goal to review or land it. A session
    /// to resume opens.</summary>
    internal async Task FillAsync(NextWorkCardViewModel card) {
        var row = card.Row;
        if (row.TargetKind is "session" or "evals" || _fill is null) {
            Open(card);
            return;
        }

        var generation = _generation;
        bool StillCurrent() => generation == _generation;
        card.Busy = true;
        try {
            string? context = null;
            NextWorkLaunchCheckoutDto? checkout = null;
            if (_canLaunch && NextWorkLaneLogic.IsLaunchable(row)) {
                // A refusal for want of a checkout still carries the prompt: the viewer picks the repository.
                var read = await _api.PrepareLaunchAsync(row.TargetKey, CancellationToken.None);
                if (read is { Kind: NextWorkReadKind.Ready, Value: { } prep }) {
                    context = prep.Prompt is { Length: > 0 } prompt ? prompt : null;
                    checkout = prep.Refusal is null ? Preferred(prep.Checkouts) : null;
                }
            }

            // The launch opens with a line a person reads; the server's prompt, written for the agent, goes last.
            var goal = context is not null ? card.Label : NextWorkLaunchText.Goal(row, card.Label, card.Href is { } href ? _api.Resolve(href) : null);
            var (machine, local, path) = checkout is { } c
                ? (c.DaemonName, string.Equals(c.DaemonName, _localDaemon, StringComparison.Ordinal), c.RepoPath)
                : (null, true, row.RepoHash is { } hash && _localCheckout is not null ? await _localCheckout(hash) : null);
            if (!StillCurrent()) return;
            if (path is not null && machine is null) machine = _localDaemon;

            await _fill(new(row.TargetKey, card.Label, goal, machine, local, path, context, context is null ? null : card.ContextSummary,
                AwaitsCheckout: path is null && row.RepoHash is not null), StillCurrent);
            if (!StillCurrent()) return;
            MarkFilled(row.TargetKey);
            if (path is null && row.RepoHash is not null)
                _notify?.Invoke($"No checkout of {Repo(row)} is known on your machines: pick its repository before you start.");
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            // Reading the known repositories or switching the launcher can fail; the command has no other handler.
            Console.Error.WriteLine($"kcap: picking next-work task {row.TargetKey} failed: {ex}");
            Console.Error.WriteLine($"kcap: could not pick the task: {ex.Message}");
            _notify?.Invoke("Couldn’t pick this task. Try again.");
        } finally {
            card.Busy = false;
        }
    }

    /// <summary>Starts an agent in this machine's checkout through the server, with the harness the composer has
    /// chosen when that checkout offers it. Without a checkout here, the row fills the composer instead.</summary>
    internal async Task StartNowAsync(NextWorkCardViewModel card) {
        if (!card.CanWorkOn) {
            await FillAsync(card);
            return;
        }

        var generation = _generation;
        card.Busy = true;
        try {
            var read = await _api.PrepareLaunchAsync(card.Key, CancellationToken.None);
            if (generation != _generation) return;
            if (read is not { Kind: NextWorkReadKind.Ready, Value: { } prep }) {
                _notify?.Invoke(NextWorkLaunchText.Prepare(read.Kind == NextWorkReadKind.Unavailable ? "unavailable" : null));
                return;
            }
            var here = prep.Refusal is null
                ? (prep.Checkouts ?? []).FirstOrDefault(c => string.Equals(c.DaemonName, _localDaemon, StringComparison.Ordinal))
                : null;
            if (here is null) {
                if (prep.Refusal is { } refusal and not "no_matching_daemon") {
                    _notify?.Invoke(NextWorkLaunchText.Prepare(refusal));
                    return;
                }
                card.Busy = false;
                await FillAsync(card);
                return;
            }

            var vendors = here.Vendors ?? [];
            var vendor = vendors.FirstOrDefault(v => string.Equals(v, _preferredVendor?.Invoke(), StringComparison.OrdinalIgnoreCase))
                ?? vendors.FirstOrDefault(v => v == "claude") ?? vendors.FirstOrDefault();
            if (vendor is null) {
                _notify?.Invoke("No harness on this machine can host an agent.");
                return;
            }

            var launch = await _api.LaunchAsync(new(card.Key, here.DaemonName, here.RepoPath, vendor, null, here.DaemonOwnerUserId), CancellationToken.None);
            switch (launch) {
                case { Kind: NextWorkReadKind.Ready, Value: { Outcome: "requested", AgentId: { } agentId } }:
                    _launched?.Invoke(agentId);
                    _ = RefreshAsync();
                    break;
                case { Kind: NextWorkReadKind.Ready, Value.Outcome: "pending" }:
                    _notify?.Invoke("The work is reserved but the launch was not confirmed. Check the sidebar before starting another agent.");
                    break;
                case { Kind: NextWorkReadKind.Ready, Value: { } result }:
                    _notify?.Invoke(NextWorkLaunchText.Start(result.Refusal));
                    break;
                case { Kind: NextWorkReadKind.Failed }:
                    // No answer is not a refusal: the server may have dispatched it and hold the claim.
                    _notify?.Invoke(NextWorkLaunchText.Unconfirmed);
                    break;
                default:
                    _notify?.Invoke(NextWorkLaunchText.Start(null));
                    break;
            }
        } finally {
            card.Busy = false;
        }
    }

    /// <summary>Picks a work item for the next launch with the server's prompt and attach. A work item belongs to no
    /// one repository, so the launcher's own stays selected unless the viewer has a checkout of the one it began in.</summary>
    public async Task PickWorkItemAsync(string workItemId, string title) {
        if (_fill is null) return;
        var key = NextWorkLaneLogic.WorkItemPrefix + workItemId;
        var generation = _generation;
        bool StillCurrent() => generation == _generation;
        try {
            var read = await _api.PrepareLaunchAsync(key, CancellationToken.None);
            if (!StillCurrent()) return;
            if (read is not { Kind: NextWorkReadKind.Ready, Value: { } prep }) {
                _notify?.Invoke(NextWorkLaunchText.Prepare(read.Kind == NextWorkReadKind.Unavailable ? "unavailable" : null));
                return;
            }
            if (prep.Refusal is { } refusal and not ("no_matching_daemon" or "repo_unknown")) {
                _notify?.Invoke(NextWorkLaunchText.Prepare(refusal));
                return;
            }
            var checkout = prep.Refusal is null ? Preferred(prep.Checkouts) : null;
            await _fill(new(key, title, title, checkout?.DaemonName,
                checkout is null || string.Equals(checkout.DaemonName, _localDaemon, StringComparison.Ordinal), checkout?.RepoPath,
                prep.Prompt is { Length: > 0 } prompt ? prompt : null), StillCurrent);
            if (!StillCurrent()) return;
            MarkFilled(key);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            Console.Error.WriteLine($"kcap: picking work item {workItemId} failed: {ex}");
            _notify?.Invoke("Couldn't pick this work item. Try again.");
        }
    }

    NextWorkLaunchCheckoutDto? Preferred(List<NextWorkLaunchCheckoutDto>? checkouts) =>
        checkouts is not { Count: > 0 } ? null
        : checkouts.FirstOrDefault(c => string.Equals(c.DaemonName, _localDaemon, StringComparison.Ordinal)) ?? checkouts[0];

    string Repo(NextWorkRow row) =>
        row.RepoHash is { } h && (_snapshot?.RepoNames ?? NextWorkSnapshot.Empty.RepoNames).TryGetValue(h, out var name) ? name : "this repository";

    internal void Dismiss(NextWorkCardViewModel card) =>
        _ = MutateAsync(() => _api.DismissAsync(card.Key, card.Row.RepoHash, CancellationToken.None), "Couldn't dismiss the suggestion.");

    internal void CloseLooseEnd(string looseEndId) =>
        _ = MutateAsync(() => _api.CloseLooseEndAsync(looseEndId, CancellationToken.None), "Couldn't mark the loose end done.");

    /// <summary>Holds the loose end out until 09:00 tomorrow, the launcher's one "not today"; the web offers the rest.</summary>
    internal void Snooze(string looseEndId) {
        var until = NextWorkSnoozeTimes.Tomorrow(_time.GetUtcNow(), _time.LocalTimeZone);
        _ = MutateAsync(() => _api.DeferLooseEndAsync(looseEndId, until, CancellationToken.None), "Couldn't snooze the loose end.");
    }

    /// <summary>One change at a time; each reruns the engine, so the list reloads after it. A pinned list applies the
    /// result when the pointer leaves, as any other refresh.</summary>
    async Task MutateAsync(Func<Task<bool>> change, string failure) {
        if (Mutating) return;
        Mutating = true;
        try {
            if (!await change()) _notify?.Invoke(failure);
        } finally {
            Mutating = false;
        }
        await RefreshAsync();
    }
}
