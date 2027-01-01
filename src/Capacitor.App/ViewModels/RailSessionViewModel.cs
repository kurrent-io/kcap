using System.Collections.Frozen;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.PullRequests;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// One session row of the rail, retaining commands and bindings across directory revisions.
public sealed class RailSessionViewModel : ReactiveObject, IDisposable {
    public const string TerminalTooltip = "Started in a terminal, not hosted by a daemon";
    public const string AttachedLabel = AttachedAgentCopy.SteeredSession;
    public const string AttachedTooltip = AttachedAgentCopy.SteeredSessionTip;

    public string Id { get; }
    public string Key { get; }
    public DateTime CreatedAt { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// The server's last activity for a listed session; null for a row only a daemon knows.
    DateTime? _lastActivityAt;
    public DateTime? LastActivityAt { get => _lastActivityAt; private set => this.RaiseAndSetIfChanged(ref _lastActivityAt, value); }
    string? _checkoutPath;
    public string? CheckoutPath { get => _checkoutPath; private set => this.RaiseAndSetIfChanged(ref _checkoutPath, value); }
    public const string UntitledLabel = "Untitled";
    /// The session's title, or <see cref="UntitledLabel"/> until the session has one.
    string _primary = UntitledLabel;
    public string Primary { get => _primary; private set => this.RaiseAndSetIfChanged(ref _primary, value); }
    bool _hasTitle;
    public bool HasTitle { get => _hasTitle; private set => this.RaiseAndSetIfChanged(ref _hasTitle, value); }
    string _vendor = "";
    public string Vendor { get => _vendor; private set => this.RaiseAndSetIfChanged(ref _vendor, value); }
    bool _hasVendor;
    public bool HasVendor { get => _hasVendor; private set => this.RaiseAndSetIfChanged(ref _hasVendor, value); }
    string? _model;
    public string? Model { get => _model; private set => this.RaiseAndSetIfChanged(ref _model, value); }
    string _meta = "";
    /// What sets the row apart beyond its title, age and status.
    public string Meta { get => _meta; private set => this.RaiseAndSetIfChanged(ref _meta, value); }
    /// The time the rail sorts by, at the title's end; empty where no time is known.
    public string Age { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    readonly ObservableAsPropertyHelper<string> _detail;
    /// The second line: a status worth a word, then <see cref="Meta"/>. Working has none, its glyph moves, so a row
    /// keeps its height as turns start and end.
    public string Detail => _detail.Value;
    readonly ObservableAsPropertyHelper<bool> _hasDetail;
    public bool HasDetail => _hasDetail.Value;
    readonly ObservableAsPropertyHelper<bool> _vendorLeads;
    /// The vendor's mark takes the leading slot while no status glyph needs it; an active status glyph replaces it in place.
    public bool VendorLeads => _vendorLeads.Value;
    readonly ObservableAsPropertyHelper<bool> _isLive;
    /// True while the session is still live (not ended or failed), so active rows stand out from ended history.
    public bool IsLive => _isLive.Value;
    public string Tooltip => MachineBadge is { Length: > 0 } machine
        ? $"{Status.Tip}\n\nMachine · remote daemon\n{machine}" : Status.Tip;
    /// The daemon name badge for a remote row; null for a local one.
    public string? MachineBadge { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? MachineTip => MachineBadge is { Length: > 0 } machine ? $"Runs on another machine, {machine}" : null;
    public bool IsRemote { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// A session the server lists with no daemon row behind it.
    public bool IsServer { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// A live server row no daemon hosts: started in a terminal.
    public bool IsTerminalSession { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// A session a daemon steers: labelled as one, never as an agent a daemon hosts.
    public bool IsAttached { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool IsEnded { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// Up to two initials of the owner's name, for a row that is not the signed-in user's.
    public string? OwnerInitials { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? OwnerAvatarUrl { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool ShowsOwner { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? OwnerName { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string OwnerTooltip { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public string RepoLabel { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    readonly ObservableAsPropertyHelper<bool> _showsRepo;
    /// The repository name moves onto the row when the groups no longer say it.
    public bool ShowsRepo => _showsRepo?.Value ?? false;
    string? _partLabel;
    /// The part of the work item the row sits under, which takes the repository's place on the row.
    public string? PartLabel { get => _partLabel; private set => this.RaiseAndSetIfChanged(ref _partLabel, value); }
    public const string SuggestedLabel = "Suggested work item";
    readonly ObservableAsPropertyHelper<bool> _isSuggested;
    /// kcap suggests a work item for this session in none.
    public bool IsSuggested => _isSuggested.Value;
    public AgentRow Row => _row.Value;

    SessionTitleEditorViewModel? _titleEditor;
    /// Set while the title is being renamed in place.
    public SessionTitleEditorViewModel? TitleEditor { get => _titleEditor; internal set => this.RaiseAndSetIfChanged(ref _titleEditor, value); }
    public ReactiveCommand<Unit, Unit> OpenCommand { get; }
    readonly ObservableAsPropertyHelper<bool> _isMarked;
    /// One of the rows the sidebar's menu acts on together.
    public bool IsMarked => _isMarked.Value;
    public ReactiveCommand<RailPullRequestMenuItem, Unit> OpenPullRequestChoiceCommand { get; }
    RailPullRequestSummary? _pullRequest;
    public RailPullRequestSummary? PullRequest => _pullRequest;
    public KcapTip PullRequestTip(RailPullRequestMenuItem item) => KcapTip.PullRequest(
        item.Subject.Number, item.Title, item.Status, item.Repository, KcapTipDetail.Field("Linked session", Primary));

    public string PullRequestChipName(RailPullRequestMenuItem item) =>
        $"Open PR {item.NumberLabel}, {item.Lifecycle}{(string.IsNullOrWhiteSpace(item.Title) ? "" : $": {item.Title}")}, for {Primary}";

    public string AllPullRequestsName => $"Show all {PullRequest?.Count ?? 0} pull requests for {Primary}";

    public KcapTip? AllPullRequestsTip => PullRequest is { } summary
        ? new($"{summary.Count} pull requests", Details: KcapTipDetail.Present(KcapTipDetail.Field("Linked session", Primary))) : null;

    public bool HasPullRequest => PullRequest is not null;
    readonly ObservableAsPropertyHelper<bool> _isSelected;
    public bool IsSelected => _isSelected.Value;

    readonly ObservableAsPropertyHelper<AgentStatusPresentation> _status;
    public AgentStatusPresentation Status => _status.Value;

    readonly ObservableAsPropertyHelper<bool> _isUnread;
    /// A turn finished and left the session waiting on the user since they last opened it.
    public bool IsUnread => _isUnread.Value;

    readonly ObservableAsPropertyHelper<string?> _wakeUpTip;
    /// The pending wake-up's line, as the status tooltip also carries it; null without one.
    public string? WakeUpTip => _wakeUpTip.Value;

    readonly ObservableAsPropertyHelper<bool> _hasWakeUp;
    public bool HasWakeUp => _hasWakeUp.Value;

    /// What a remote or server row says while the server lane is down: it cannot update, so it is
    /// the last state the server reported. The window's connection notice says how to reconnect.
    public const string LaneStaleNote = "Not connected to the server, so this is the last known state";

    readonly ObservableAsPropertyHelper<bool> _isLaneStale;
    /// A remote or server row while the server lane is not connected; a local row never is.
    public bool IsLaneStale => _isLaneStale.Value;
    readonly ObservableAsPropertyHelper<string?> _laneNote;
    public string? LaneNote => _laneNote.Value;

    readonly ObservableAsPropertyHelper<string> _rowAccessibleName;
    /// The row's name, with a lane that cannot update it when it cannot.
    public string RowAccessibleName => _rowAccessibleName.Value;

    readonly CompositeDisposable _disposables = new();
    readonly BehaviorSubject<AgentRow> _row;
    readonly TimeProvider _time;
    RailSort _sort = RailSort.LastUpdated;
    RunningWork _work;

    public RailSessionViewModel(
            AgentRow row, IObservable<string?> selectedSessionKey,
            IObservable<IReadOnlySet<string>> agentsWithPending, IObservable<bool> remoteStale,
            Action<string> openLocal, Action<string> openRemote, TimeProvider time,
            IObservable<IReadOnlySet<string>>? agentsAwaitingAnswer = null,
            IObservable<IReadOnlyDictionary<string, RunningWork>>? agentsRunningWork = null,
            IObservable<IReadOnlyDictionary<string, RailPullRequestSummary>>? pullRequests = null,
            IObservable<bool>? localOnAppServer = null, Action<string, AgentOrigin, PullRequestSubjectDto?>? openPullRequest = null,
            IObservable<Unit>? ageTicks = null,
            Action<string>? openServer = null, IObservable<RailGrouping>? grouping = null,
            IObservable<RailSort>? sort = null, IObservable<string>? part = null,
            IObservable<IReadOnlySet<string>>? suggested = null,
            IObservable<IReadOnlySet<string>>? marked = null,
            IObservable<IReadOnlyDictionary<string, SessionWakeUps>>? wakeUps = null,
            IObservable<SessionModelCatalog>? models = null, ISet<string>? unreadKeys = null,
            IObservable<string?>? frontSessionKey = null) {
        _time = time;
        _row = new BehaviorSubject<AgentRow>(row).DisposeWith(_disposables);
        Id = row.Id;
        Key = row.Key;
        UpdateFields(row);
        ageTicks?.Subscribe(_ => RefreshAge()).DisposeWith(_disposables);
        sort?.DistinctUntilChanged().Subscribe(next => {
            _sort = next;
            RefreshAge();
        }).DisposeWith(_disposables);
        (pullRequests ?? Observable.Return<IReadOnlyDictionary<string, RailPullRequestSummary>>(
                FrozenDictionary<string, RailPullRequestSummary>.Empty))
            .CombineLatest(localOnAppServer ?? Observable.Return(true), _row, (map, localReadable, current) =>
                current.SessionId is { Length: > 0 } sid && (current.Origin != AgentOrigin.Local || localReadable)
                    ? map.GetValueOrDefault(sid) : null)
            .DistinctUntilChanged()
            .Subscribe(summary => {
                this.RaiseAndSetIfChanged(ref _pullRequest, summary, nameof(PullRequest));
                this.RaisePropertyChanged(nameof(HasPullRequest));
                this.RaisePropertyChanged(nameof(AllPullRequestsName));
            }).DisposeWith(_disposables);
        var selectionKey = SelectionKey(row);
        _isMarked = (marked ?? Observable.Return<IReadOnlySet<string>>(FrozenSet<string>.Empty))
            .Select(keys => keys.Contains(row.Key)).DistinctUntilChanged()
            .ToProperty(this, x => x.IsMarked, initialValue: false)
            .DisposeWith(_disposables);
        _isSelected = selectedSessionKey.Select(sel => sel == selectionKey)
            .ToProperty(this, x => x.IsSelected, initialValue: false)
            .DisposeWith(_disposables);

        var answering = agentsAwaitingAnswer ?? Observable.Return<IReadOnlySet<string>>(FrozenSet<string>.Empty);
        var work = agentsRunningWork ?? Observable.Return<IReadOnlyDictionary<string, RunningWork>>(FrozenDictionary<string, RunningWork>.Empty);
        _row.CombineLatest(work, (current, running) => running.GetValueOrDefault(current.Key))
            .DistinctUntilChanged()
            .Subscribe(next => {
                _work = next;
                RefreshMeta();
            }).DisposeWith(_disposables);
        var catalog = models?.ObserveOn(RxSchedulers.MainThreadScheduler) ?? Observable.Return(SessionModelCatalog.Empty);
        // The age ticks move "in 4m" along; the fact changes at most once a minute.
        var wakeUpFact = _row.CombineLatest(
                wakeUps ?? Observable.Return<IReadOnlyDictionary<string, SessionWakeUps>>(FrozenDictionary<string, SessionWakeUps>.Empty),
                localOnAppServer ?? Observable.Return(true),
                (ageTicks ?? Observable.Empty<Unit>()).StartWith(Unit.Default),
                (current, map, localReadable, _) => current.SessionId is { Length: > 0 } sid && (current.Origin != AgentOrigin.Local || localReadable)
                    ? WakeUpText.Fact(map.GetValueOrDefault(sid), time) : null)
            .DistinctUntilChanged()
            .Replay(1).RefCount();
        _wakeUpTip = wakeUpFact.ToProperty(this, x => x.WakeUpTip, initialValue: null).DisposeWith(_disposables);
        _hasWakeUp = wakeUpFact.Select(fact => fact is not null).ToProperty(this, x => x.HasWakeUp, initialValue: false).DisposeWith(_disposables);
        _status = _row.CombineLatest(agentsWithPending, answering, work, catalog, wakeUpFact,
                (current, pending, asked, running, labels, fact) => (Row: current, Pending: pending.Contains(current.Id), Asked: asked.Contains(current.Id),
                    Work: running.GetValueOrDefault(current.Key), Model: labels.LabelFor(current), WakeUp: fact))
            .DistinctUntilChanged()
            .Select(state => SessionStatusDots.ForRow(state.Row, state.Pending, state.Asked, state.Work, state.Model, state.WakeUp))
            .ToProperty(this, x => x.Status, initialValue: SessionStatusDots.ForRow(row, pending: false))
            .DisposeWith(_disposables);
        var detail = this.WhenAnyValue(x => x.Status, x => x.Meta, DetailFor).DistinctUntilChanged().Replay(1).RefCount();
        _detail = detail.ToProperty(this, x => x.Detail, initialValue: DetailFor(Status, Meta)).DisposeWith(_disposables);
        _hasDetail = detail.Select(text => text.Length > 0)
            .ToProperty(this, x => x.HasDetail, initialValue: Detail.Length > 0).DisposeWith(_disposables);
        _vendorLeads = this.WhenAnyValue(x => x.Status, x => x.HasVendor, (status, known) => known && !status.HasGlyph)
            .ToProperty(this, x => x.VendorLeads, initialValue: HasVendor && !Status.HasGlyph).DisposeWith(_disposables);
        _isLive = this.WhenAnyValue(x => x.Status, status => !status.Ended && !status.IsDanger)
            .ToProperty(this, x => x.IsLive, initialValue: !Status.Ended && !Status.IsDanger).DisposeWith(_disposables);
        var inFront = (frontSessionKey ?? selectedSessionKey).Select(key => key == selectionKey).StartWith(false);
        _isUnread = this.WhenAnyValue(x => x.Status).CombineLatest(inFront, (status, opened) => (status.Kind, opened))
            .Scan((Unread: unreadKeys?.Contains(Key) == true, Kind: Status.Kind), (last, next) => (NextUnread(last.Unread, last.Kind, next.Kind, next.opened), next.Kind))
            .Select(state => state.Unread)
            .DistinctUntilChanged()
            .Do(unread => {
                if (unread) unreadKeys?.Add(Key);
                else unreadKeys?.Remove(Key);
            })
            .ToProperty(this, x => x.IsUnread, initialValue: false)
            .DisposeWith(_disposables);

        _isLaneStale = _row.CombineLatest(remoteStale, (current, laneStale) =>
                current.Origin is AgentOrigin.Remote or AgentOrigin.Server && laneStale)
            .ToProperty(this, x => x.IsLaneStale, initialValue: false)
            .DisposeWith(_disposables);
        _laneNote = this.WhenAnyValue(x => x.IsLaneStale).Select(stale => stale ? LaneStaleNote : null)
            .ToProperty(this, x => x.LaneNote, initialValue: null)
            .DisposeWith(_disposables);

        _rowAccessibleName = this.WhenAnyValue(x => x.Primary, x => x.IsLaneStale, RowName)
            .ToProperty(this, x => x.RowAccessibleName, initialValue: Primary)
            .DisposeWith(_disposables);

        part?.Subscribe(label => PartLabel = label).DisposeWith(_disposables);
        _isSuggested = (suggested ?? Observable.Return<IReadOnlySet<string>>(FrozenSet<string>.Empty))
            .CombineLatest(_row, (sessions, current) => SessionIds.Canonical(current.SessionId) is { } id && sessions.Contains(id))
            .DistinctUntilChanged()
            .ToProperty(this, x => x.IsSuggested, initialValue: false)
            .DisposeWith(_disposables);
        _showsRepo = (grouping ?? Observable.Return(RailGrouping.Repository)).CombineLatest(_row, (mode, current) =>
                part is null && mode != RailGrouping.Repository && current.RepoGroupLabel is { Length: > 0 } label && label != RepoIdentity.NoRepository.Label)
            .ToProperty(this, x => x.ShowsRepo, initialValue: false)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.PartLabel, x => x.ShowsRepo).Subscribe(_ => RefreshMeta()).DisposeWith(_disposables);

        OpenCommand = ReactiveCommand.Create(() => {
            if (IsServer) openServer?.Invoke(row.Id);
            else (IsRemote ? openRemote : openLocal)(row.Id);
        });
        _disposables.Add(OpenCommand);
        OpenPullRequestChoiceCommand = ReactiveCommand.Create<RailPullRequestMenuItem>(item => {
            if (PullRequest?.MenuItems.Any(current => current.Subject == item.Subject) == true)
                openPullRequest?.Invoke(Id, Origin(), item.Subject);
        });
        _disposables.Add(OpenPullRequestChoiceCommand);
    }

    static string RowName(string name, bool laneStale) => laneStale ? $"{name}, {LaneStaleNote}" : name;

    AgentOrigin Origin() => IsServer ? AgentOrigin.Server : IsRemote ? AgentOrigin.Remote : AgentOrigin.Local;

    /// Opening the row or the agent progressing again clears it; progress ending in a wait on the user sets it.
    static bool NextUnread(bool unread, AgentStatusKind last, AgentStatusKind kind, bool opened) =>
        !opened && !kind.IsProgressing() && (unread || last.IsProgressing() && kind.WaitsOnUser());

    internal void Update(AgentRow row) {
        UpdateFields(row);
        _row.OnNext(row);
    }

    string? _renamedTo;
    /// A rename shown ahead of the row's source until the source carries it; null shows the source's title again.
    internal void ShowRenamed(string? title) {
        _renamedTo = title;
        UpdateFields(Row);
    }

    internal void ForgetRenamed(string? title) {
        if (_renamedTo == title) ShowRenamed(null);
    }

    void UpdateFields(AgentRow row) {
        var oldPrimary = Primary;
        var oldMachine = MachineBadge;
        CreatedAt = row.CreatedAt;
        LastActivityAt = row.LastActivityAt;
        CheckoutPath = (row.WorkLocation == WorkLocationText.Borrowed ? row.BorrowedFrom : row.WorktreePath) ?? row.RepoPath;
        if (_renamedTo is not null && row.Title == _renamedTo) _renamedTo = null;
        var title = _renamedTo ?? row.Title;
        HasTitle = !string.IsNullOrWhiteSpace(title);
        Primary = HasTitle ? title! : UntitledLabel;
        Vendor = row.Vendor;
        HasVendor = !string.IsNullOrEmpty(row.Vendor);
        Model = string.IsNullOrEmpty(row.Model) ? null : row.Model;
        IsServer = row.Origin == AgentOrigin.Server;
        IsTerminalSession = row.IsTerminalSession;
        IsAttached = row.IsAttached;
        IsEnded = row.IsEndedSession;
        OwnerInitials = Initials(row.OwnerName);
        var avatar = string.IsNullOrEmpty(row.OwnerAvatarUrl) ? null : row.OwnerAvatarUrl;
        ShowsOwner = (OwnerInitials is not null || avatar is not null) && row.OwnerIsViewer != true;
        // A hidden badge's avatar still fetches, so only a shown one gets the URL.
        OwnerAvatarUrl = ShowsOwner ? avatar : null;
        OwnerName = string.IsNullOrWhiteSpace(row.OwnerName) ? null : row.OwnerName;
        OwnerTooltip = row.OwnerName is { Length: > 0 } owner ? $"{owner}\nOwner" : "";
        RepoLabel = row.RepoGroupLabel;
        Meta = MetaFor(row);
        Age = AgeFor(row);
        MachineBadge = row.MachineBadge;
        IsRemote = row.Origin == AgentOrigin.Remote;

        if (oldPrimary != Primary) {
            this.RaisePropertyChanged(nameof(AllPullRequestsName));
        }
        if (oldMachine != MachineBadge) {
            this.RaisePropertyChanged(nameof(MachineTip));
            this.RaisePropertyChanged(nameof(Tooltip));
        }
    }

    void RefreshMeta() => Meta = MetaFor(_row.Value);

    static string DetailFor(AgentStatusPresentation status, string meta) =>
        Join((status.HasGlyph && status.Kind != AgentStatusKind.Working) || status.IsRunningUnknownTurn ? status.Label : null, meta);

    string AgeFor(AgentRow row) {
        var created = AsUtc(row.CreatedAt);
        if (row is { IsEndedSession: true, EndedAt: { } ended })
            return Since(_sort == RailSort.Created ? created : AsUtc(row.LastActivityAt ?? ended));
        // A registration time moves with every daemon reconnect, so it is not shown as the session's age.
        DateTime? started = row is { Origin: AgentOrigin.Remote, CreatedAtIsSessionStart: false } ? null : created;
        var shown = _sort != RailSort.Created && row.LastActivityAt is { } active ? AsUtc(active) : started;
        return shown is { } at ? Since(at) : "";
    }

    string MetaFor(AgentRow row) {
        if (row is { IsEndedSession: true, EndedAt: not null }) return PlaceLabel ?? "";
        var kind = row.Kind is "agent" or "session" or AgentActionService.AttachedKind ? null : row.Kind;
        var borrowed = row.WorkLocation == WorkLocationText.Borrowed ? "borrowed" : null;
        var live = SessionStatusDots.LiveSubagents(row.LiveSubagents, _work);
        var subagents = live > 0 ? $"{live} subagent{(live == 1 ? "" : "s")}" : null;
        return Join(kind, borrowed, subagents, PlaceLabel);
    }

    string? PlaceLabel => PartLabel is { } part ? part == RailWorkItem.NoPart ? null : part
        : ShowsRepo ? RepoLabel : null;

    string Since(DateTime utc) => RelativeTime.Compact(new DateTimeOffset(utc), _time.GetUtcNow(), _time.LocalTimeZone);

    /// A local stamp is converted rather than relabelled: relabelling shifts it by the UTC offset,
    /// enough to move an age across a day boundary.
    internal static DateTime AsUtc(DateTime at) =>
        at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc);

    void RefreshAge() {
        var row = _row.Value;
        if (row.Origin == AgentOrigin.Pending) return;
        Age = AgeFor(row);
    }

    /// A daemon row still running, that the viewer may control, as the workspace's Stop requires.
    internal static bool Stoppable(AgentRow row) =>
        row.Origin is AgentOrigin.Local or AgentOrigin.Remote
        && row.Status is not ("Completed" or AgentRow.DaemonDownStatus)
        && AgentViewerAccess.From(row.ViewerRights).CanPressKeys;

    internal static string? Initials(string? name) {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Concat(words.Take(2).Select(word => char.ToUpperInvariant(word[0])));
    }

    static string Join(params string?[] parts) =>
        string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));

    /// Pending launches open a local workspace; publication must keep that row selected.
    internal static string SelectionKey(AgentRow row) => row.Origin == AgentOrigin.Pending ? $"local:{row.Id}" : row.Key;

    public void Dispose() => _disposables.Dispose();
}
