using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Capacitor.App.Services;
using Capacitor.App.Services.Composer;
using Capacitor.App.ViewModels.Composer;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Handoff;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// The composer of an ended server session. Send resumes the session in place where that works and hands it
/// off to a new one where it doesn't, and the user is not asked which. Neither degrades into an ordinary
/// launch: a resume needs both hops' resume-in-place/1 and the daemon's probe, a hand-off their handoff/1
/// and a probed start. The start is read from the checkout's own refs; origin is contacted only once the
/// user sends, since showing the composer is no request to reach off the machine.
public sealed class HandoffComposerViewModel : ReactiveObject, IDisposable, IComposer {
    public const string ServerTooOld = "Your kcap server can't continue ended sessions yet";
    public const string DaemonTooOld = "Your local kcap daemon can't continue ended sessions yet. Update kcap.";
    public const string ServerUnreachable = "Couldn't reach your kcap server";
    public const string DaemonNotRunning = "Your local kcap daemon isn't running. Start it to continue this session.";
    public const string ContextUnavailable = "Couldn't load this session's details from your kcap server";
    public const string NoRepository = "This session isn't linked to a GitHub repository, so it can't be continued";
    public const string NoRemote     = "This session's repository has no remote, so it can't be continued";
    public const string ProbeFailed = "Your local kcap daemon didn't answer, so this session can't be continued yet";
    public const string CheckoutUnreadable = "Your local kcap daemon couldn't read this checkout, so this session can't be continued yet";
    public const string AccountMoved =
        "Origin points to another checkout, which uses a different account, so nothing was started. Check the account and send again.";
    public const string OriginSignInNeeded = "Couldn't sign in to origin, so nothing was started. Set up git's sign-in for it on this machine and send again.";
    public const string OriginTimedOut = "Origin didn't answer in time, so nothing was started. Send again to retry.";
    public const string OriginOffline = "Couldn't reach origin, so nothing was started. Check this machine's network and send again.";
    public const string OriginUnreadable = "Couldn't read origin, so nothing was started.";
    public const string InvalidTarget = "There's no branch or commit to continue this session from";
    public const string SignInToContinue = "Sign in to your kcap server to continue this session";
    public const string DaemonOnAnotherServer = "Your local kcap daemon is connected to a different kcap server, so it can't continue this session";
    public const string ChangedDuringUpload = "Your kcap daemon or server changed while the files uploaded. Send again.";
    public const string WaitingForDaemon = "Waiting for your local kcap daemon…";
    public const string Starting = "Starting…";
    public const string StillActive = "This session is still active. You can continue it once it stops.";
    public const string ContinuedElsewhere = "This session is already being continued somewhere else.";
    public const string FilesNotAccepted = "This session can't take files. Remove them to continue it.";

    public static string NoCheckout(string owner, string name) => $"There's no checkout of {owner}/{name} on this machine";
    static string NotAllowed(string path) => $"Your local kcap daemon isn't allowed to work in {path}";

    /// git's stderr for a failed read of origin, as one line. The detail itself only goes to the log: it
    /// spans lines and speaks of prompts the user never saw.
    public static string OriginUnreachable(string? detail) => ReasonFor(HandoffProbe.OriginFailure(detail), null, null);

    /// FromOrigin is a start origin itself named; OriginFailed is a read of origin that did not answer.
    sealed record Evaluation(
        string? Reason, HandoffLaunchStart? Start = null, string? Checkout = null, string? WorkWarning = null,
        bool Waiting = false, HandoffProbe.Plan? Plan = null, bool FromOrigin = false, bool OriginFailed = false);

    RepoSessionDto _session;
    readonly IDaemonClientService _daemon;
    readonly ILaunchClient _launch;
    readonly IServerSessionsService _sessions;
    readonly ILocalControlOps _ops;
    readonly LocalCheckoutFinder _finder;
    readonly Func<CancellationToken, Task<IReadOnlyList<string>>> _candidateRoots;
    readonly HandoffDrafts _drafts;
    readonly IAttachmentUploader _uploader;
    readonly IAgentDirectory? _directory;
    readonly Func<int> _navigationGeneration;
    readonly Action<string, AgentOrigin, int> _openSessionIfCurrent;
    readonly Action<string> _closeFailedLaunch;
    readonly Func<string, PinPresentation, Task<bool>> _reopenSource;
    readonly IAppNotifier _notifier;
    readonly string? _appServerUrl;
    readonly Action<int>? _onUnauthorized;
    readonly TimeProvider _time;
    readonly Func<string?>? _localMachineId;
    readonly CancellationToken _shutdown;
    readonly HandoffChoicesViewModel _choices;
    readonly CompositeDisposable _disposables = new();

    volatile AttachStatus? _attach;
    volatile DaemonStatusDto? _snapshot;
    volatile bool _serverConnected;
    volatile bool _signedOut;
    volatile int _laneEpoch;
    bool _initialized;
    bool _disposed;
    bool _recheckAfterLaunch;
    IReadOnlySet<string>? _features;
    HandoffContextDto? _context;
    // Seeded once: a later check must not move a chip the user has been looking at.
    bool _choicesSeeded;
    Task<ActivitySessionDto?>? _source;
    string? _checkout;
    HandoffProbe.Plan? _plan;
    bool _originChecked;
    string? _workWarning;
    bool _checkingOrigin;
    CancellationTokenSource? _evaluation;
    string? _accountError;

    /// <param name="candidateRoots">Repositories this machine knows besides the session's own
    /// checkout: the launcher's and the daemon agents' roots.</param>
    /// <param name="navigationGeneration">Read before the launch call; an open under an older
    /// generation is refused (MainWindowViewModel.OpenSessionIfCurrent).</param>
    /// <param name="closeFailedLaunch">MainWindowViewModel.CloseFailedLaunch.</param>
    /// <param name="reopenSource">MainWindowViewModel.ReopenServerSessionAsync, after a delayed
    /// failure; the reopened session's composer takes the draft back.</param>
    /// <param name="notifier">Says where the draft went when the source was not reopened.</param>
    /// <param name="appServerUrl">The app's server: the local daemon must be connected to it, since the
    /// launch reaches the daemon through that server.</param>
    /// <param name="onUnauthorized">IServerLane's ParkSignedOut, for a 401 on an upload or a launch.</param>
    /// <param name="localMachineId">This app's machine id, which a session recorded here carries; null offers no Resume.</param>
    /// <param name="accounts">The local daemon's accounts and usage clock; null offers no account.</param>
    /// <param name="accountMemory">Where the launcher remembers an account per repository.</param>
    public HandoffComposerViewModel(
            RepoSessionDto session, IDaemonClientService daemon, ILaunchClient launch, IServerSessionsService sessions,
            ILocalControlOps ops, LocalCheckoutFinder finder, Func<CancellationToken, Task<IReadOnlyList<string>>> candidateRoots,
            HandoffDrafts drafts, IObservable<ServerLaneStatus> laneStatus, IAttachmentUploader uploader, IAgentDirectory? directory,
            Func<int> navigationGeneration, Action<string, AgentOrigin, int> openSessionIfCurrent,
            Action<string> closeFailedLaunch, Func<string, PinPresentation, Task<bool>> reopenSource, IAppNotifier notifier,
            string? appServerUrl,
            IObservable<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>>? modelCatalog = null,
            Action<int>? onUnauthorized = null, TimeProvider? time = null,
            Func<string?>? localMachineId = null,
            AccountReadings? accounts = null, AppStateStore? accountMemory = null,
            ComposerPickers? pickers = null, CancellationToken shutdown = default) {
        _session = session;
        _daemon = daemon;
        _launch = launch;
        _sessions = sessions;
        _ops = ops;
        _finder = finder;
        _candidateRoots = candidateRoots;
        _drafts = drafts;
        _uploader = uploader;
        _directory = directory;
        _navigationGeneration = navigationGeneration;
        _openSessionIfCurrent = openSessionIfCurrent;
        _closeFailedLaunch = closeFailedLaunch;
        _reopenSource = reopenSource;
        _notifier = notifier;
        _appServerUrl = appServerUrl;
        _onUnauthorized = onUnauthorized;
        _time = time ?? TimeProvider.System;
        _localMachineId = localMachineId;
        _shutdown = shutdown;
        _choices = new HandoffChoicesViewModel(daemon, session.Vendor, modelCatalog, session.Cwd, accounts, accountMemory)
            .DisposeWith(_disposables);
        Picker = pickers?.Create(this.WhenAnyValue(x => x.ResumesSession)
                .CombineLatest(_choices.WhenAnyValue(x => x.RepoPath, x => x.SelectedVendor, x => x.AccountRows,
                        (repo, vendor, accounts) => PickerContext(repo, vendor, ComposerContext.AccountOf(accounts))),
                    (resume, handoff) => resume ? PickerContext(_session.Cwd, _session.Vendor, RecordedAccount()) : handoff))
            .DisposeWith(_disposables);
        // A pick answers the refusal of the one before it.
        _choices.WhenAnyValue(x => x.AccountRows)
            .Skip(1)
            .Subscribe(_ => {
                if (_accountError is not null && Error == _accountError) Error = null;
                _accountError = null;
            })
            .DisposeWith(_disposables);

        daemon.Status.Subscribe(s => _attach = s).DisposeWith(_disposables);
        daemon.Snapshots.Subscribe(s => _snapshot = s).DisposeWith(_disposables);
        var connected = laneStatus.Select(s => s.State == ServerLaneState.Connected);
        connected.Subscribe(c => _serverConnected = c).DisposeWith(_disposables);
        connected
            .DistinctUntilChanged()
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(c => IsServerConnected = c)
            .DisposeWith(_disposables);
        laneStatus.Subscribe(s => {
            _signedOut = s.State == ServerLaneState.SignedOut;
            _laneEpoch = s.Epoch;
        }).DisposeWith(_disposables);
        // A reconnect may reach an upgraded server or another account, so what the last connection
        // read is read again.
        connected
            .DistinctUntilChanged()
            .Skip(1)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(c => {
                if (c) {
                    _features = null;
                    _context = null;
                    if (!_choicesSeeded) _source = null;
                }
                Recheck();
            })
            .DisposeWith(_disposables);
        // HandoffDrafts publishes on the UI thread.
        drafts.FailedFor
            .Where(id => id == session.SessionId)
            .Subscribe(_ => OnLaunchFailed())
            .DisposeWith(_disposables);
        // A daemon that connects, restarts, updates or moves server under an open composer answers again.
        daemon.Status
            .Select(s => (s.State, Handoff: HasHandoff(s), Local: HasLocalProbe(s), Resume: HasResume(s)))
            .DistinctUntilChanged()
            .Skip(1)
            .Select(_ => Unit.Default)
            .Merge(daemon.Snapshots.Select(s => s.Daemon.ServerUrl).DistinctUntilChanged().Skip(1).Select(_ => Unit.Default))
            .Merge(_choices.WhenAnyValue(x => x.Harnesses).Select(HasAvailableHarness).DistinctUntilChanged().Skip(1).Select(_ => Unit.Default))
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(_ => Recheck())
            .DisposeWith(_disposables);

        // The upload gate a hand-off re-runs, published on the UI thread for the attach button.
        var canAttach = connected
            .CombineLatest(daemon.Status.Select(s => s.Capabilities),
                (signedIn, caps) => HomeViewModel.CanAttachTo(signedIn, caps, [], null, daemon.DaemonName, remote: false))
            .DistinctUntilChanged()
            .ObserveOn(RxSchedulers.MainThreadScheduler);
        _canAttach = canAttach.ToProperty(this, x => x.CanAttach, initialValue: false).DisposeWith(_disposables);
        _attachHint = connected
            .CombineLatest(canAttach, HomeViewModel.AttachHintFor)
            .DistinctUntilChanged()
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .ToProperty(this, x => x.AttachHint, initialValue: null)
            .DisposeWith(_disposables);

        Tray.WhenAnyValue(t => t.HasAttachments)
            .Skip(1)
            .Subscribe(_ => RaiseRoute())
            .DisposeWith(_disposables);

        var canHandOff = this.WhenAnyValue(x => x.ProbedStart, x => x.StartsFromOrigin, x => x.DisabledReason,
                (start, fromOrigin, reason) => (start is not null || fromOrigin) && reason is null)
            .CombineLatest(_choices.WhenAnyValue(x => x.AccountPending), (ready, pending) => ready && !pending);
        var hasMessage = this.WhenAnyValue(x => x.Text)
            .CombineLatest(Tray.WhenAnyValue(t => t.HasAttachments), (text, files) => files || !string.IsNullOrWhiteSpace(text));
        var idle = this.WhenAnyValue(x => x.IsLaunching, x => x.IsResuming, (launching, resuming) => !launching && !resuming);
        var canSend = this.WhenAnyValue(x => x.ResumesSession, x => x.IsServerConnected, (resumes, connected) => (Resumes: resumes, Connected: connected))
            .CombineLatest(canHandOff, hasMessage, idle,
                (route, handOff, message, free) => message && free && (route.Resumes ? route.Connected : handOff));
        SendCommand = ReactiveCommand.CreateFromTask(SendAsync, canSend);
        // An unobserved command fault takes ReactiveUI's crash path, and a launch can fault after
        // Dispose, so the observer lives as long as the command rather than in _disposables.
        SendCommand.ThrownExceptions
            .Subscribe(ex => Console.Error.WriteLine($"kcap: send to ended session: {ex.Message}"));
    }

    public AttachmentTray Tray { get; } = new();

    readonly ObservableAsPropertyHelper<bool> _canAttach;
    public bool CanAttach => _canAttach.Value;
    readonly ObservableAsPropertyHelper<string?> _attachHint;
    public string? AttachHint => _attachHint.Value;
    public int FreeSlots => Tray.FreeSlots;
    string? _intakeNotice;

    /// The tray takes what it can; the rest becomes the error until the next intake.
    public void Accept(IntakeResult result) {
        if (_intakeNotice is not null && Error == _intakeNotice) Error = null;
        _intakeNotice = null;
        var refused = new List<IntakeRefusal>(result.Refused);
        refused.AddRange(Tray.AddAll(result.Accepted));
        if (RefusalNotice.Render(refused) is not { } notice) return;
        _intakeNotice = notice;
        Error = notice;
    }

    public ILaunchChoices Choices => _choices;

    public ComposerPicker? Picker { get; }

    static ComposerContext? PickerContext(string? repo, string? vendor, ResolvedAccount? account) =>
        repo is { Length: > 0 } ? new ComposerContext(repo, HarnessId.From(vendor), Account: account) : null;

    ResolvedAccount? RecordedAccount() =>
        _session.Recording is { ConfigDir: { Length: > 0 } store } recording
            ? new ResolvedAccount(store, recording.AccountId, AccountRows.LastSegment(store))
            : null;

    public ReactiveCommand<Unit, Unit> SendCommand { get; }

    /// Every check passed at the last answer, so the session can be resumed where it ran.
    public bool ResumeOffered {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseRoute();
        }
    }

    /// A lapse of the server lane keeps the last resume answer, unusable until the lane is back.
    public bool IsServerConnected {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(Notice));
        }
    }

    /// Send resumes the session itself. A resume carries no files, so staging one makes Send a hand-off.
    public bool ResumesSession => ResumeOffered && !Tray.HasAttachments;

    /// The new session's agent, model and account, shown once there is a checkout for it to start from.
    public bool ShowsChoices => !ResumesSession && _checkout is not null;

    void RaiseRoute() {
        this.RaisePropertyChanged(nameof(ResumesSession));
        this.RaisePropertyChanged(nameof(ShowsChoices));
        this.RaisePropertyChanged(nameof(Notice));
        this.RaisePropertyChanged(nameof(WorkWarning));
    }

    /// Why Send cannot run. A resume needs only the server, so what stops a hand-off is not shown for one. A resume under
    /// way makes the session read as active, which is no reason to show either.
    public string? Notice {
        get {
            if (DisabledReason is null || !IsServerConnected) return DisabledReason;
            if (ResumesSession || IsResuming) return null;
            return ResumeOffered ? FilesNotAccepted : DisabledReason;
        }
    }

    public string? WorkWarning => ShowsChoices ? _workWarning : null;

    /// A resume was accepted and is being judged; the view turns live on success, the draft comes back on failure.
    public bool IsResuming => ResumingAgent is not null;

    string? ResumingAgent {
        get;
        set {
            if (field == value) return;
            field = value;
            this.RaisePropertyChanged(nameof(IsResuming));
            this.RaisePropertyChanged(nameof(Notice));
            this.RaisePropertyChanged(nameof(Progress));
        }
    }

    public string Text {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    public string? DisabledReason {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(Notice));
        }
    }

    /// What the composer is waiting on while Send cannot run yet and nothing is wrong.
    public string? Progress => IsLaunching || IsResuming ? Starting : IsWaitingForDaemon ? WaitingForDaemon : null;

    bool IsWaitingForDaemon {
        get;
        set {
            if (field == value) return;
            field = value;
            this.RaisePropertyChanged(nameof(Progress));
        }
    }

    /// What went wrong with the last launch or intake; shown beside DisabledReason, never instead of it.
    public string? Error {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// Where a hand-off starts, which a launch sends unchanged.
    public HandoffLaunchStart? ProbedStart {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// Nothing on this machine names the start, so Send asks origin and launches from its answer.
    public bool StartsFromOrigin {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsLaunching {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(Progress));
        }
    }

    /// Takes back what an earlier composer of this session left unsent, then a draft a failed launch
    /// left, before anything is read.
    public Task InitializeAsync(CancellationToken ct) {
        if (_drafts.TakeUnsent(_session.SessionId) is { } unsent) Apply(unsent);
        if (_drafts.TakeFailed(_session.SessionId) is { } failed) Apply(failed);
        _initialized = true;
        return ReevaluateAsync(ct);
    }

    /// A later revision of the session's row: the composer keeps its text, tray and chips and checks
    /// again against the new source. The chips' vendor was only a seed, so it stays the user's.
    public void UpdateSource(RepoSessionDto session) {
        if (_disposed || session == _session) return;
        _session = session;
        _context = null;
        Recheck();
    }

    /// A check asked for during a launch runs once the launch returns.
    void Recheck() {
        if (!_initialized || _disposed) return;
        if (IsLaunching) { _recheckAfterLaunch = true; return; }
        _ = ReevaluateAsync(CancellationToken.None);
    }

    internal Task PendingEvaluationForTesting { get; private set; } = Task.CompletedTask;

    Task ReevaluateAsync(CancellationToken ct) => PendingEvaluationForTesting = RunEvaluationAsync(ct);

    async Task RunEvaluationAsync(CancellationToken ct) {
        if (_disposed) return;
        _evaluation?.Cancel();
        _evaluation?.Dispose();
        var cts = _evaluation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown, ct);
        ProbedStart = null;
        StartsFromOrigin = false;
        Evaluation result;
        string? undecided = null;
        try {
            (var offered, undecided) = await CheckResumeAsync(cts.Token);
            if (_disposed || cts.IsCancellationRequested || !ReferenceEquals(cts, _evaluation)) return;
            // No answer, such as with the server out of reach, keeps the last one.
            if (undecided is not ProbeFailed) ResumeOffered = offered;
            // A session that is running or held elsewhere holds Send on both routes: a hand-off would launch beside it.
            result = undecided is StillActive or ContinuedElsewhere ? new(undecided) : await EvaluateAsync(cts.Token);
            // Send must not start a new session while resuming this one may still turn out to work.
            if (undecided is not null && !ResumeOffered && result is { Reason: null, Waiting: false }) result = new(undecided);
        } catch (OperationCanceledException) when (cts.IsCancellationRequested) {
            return;
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: hand-off check: {ex.Message}");
            result = new(ProbeFailed);
        }
        if (_disposed || cts.IsCancellationRequested || !ReferenceEquals(cts, _evaluation)) return;
        IsWaitingForDaemon = result.Waiting;
        Show(result);
        // Nothing else re-checks a failed read while the lane and the daemon stay connected.
        if (undecided is StillActive or ContinuedElsewhere) _ = RetryAsync(ActiveRetry, cts.Token);
        else if (undecided is not null || result.Reason is ContextUnavailable or ProbeFailed or ServerUnreachable or CheckoutUnreadable)
            _ = RetryAsync(TransientRetry, cts.Token);
    }

    void Show(Evaluation result) {
        DisabledReason = result.Reason;
        _checkout = result.Checkout;
        _choices.SetRepository(result.Checkout);
        _plan = result.Plan;
        _originChecked = result.FromOrigin;
        _workWarning = result.WorkWarning;
        ProbedStart = result.Reason is null ? result.Start : null;
        StartsFromOrigin = result is { Reason: null, Start: null, Plan: not null };
        RaiseRoute();
    }

    internal static readonly TimeSpan TransientRetry = TimeSpan.FromSeconds(30);

    /// A stop settles within seconds, and Send waits for it.
    internal static readonly TimeSpan ActiveRetry = TimeSpan.FromSeconds(5);

    async Task RetryAsync(TimeSpan delay, CancellationToken ct) {
        try { await Task.Delay(delay, _time, ct); }
        catch (OperationCanceledException) { return; }
        Recheck();
    }

    async Task<Evaluation> EvaluateAsync(CancellationToken ct) {
        if (!_serverConnected) return new(_signedOut ? SignInToContinue : ServerUnreachable);
        // Null is no answer at all, which says nothing about the server's version.
        if (await FeaturesAsync(ct) is not { } features) return new(ServerUnreachable);
        if (!features.Contains(HandoffWire.Capability)) return new(ServerTooOld);

        switch (_attach) {
            case null or { State: AttachState.Connecting }: return new(null, Waiting: true);
            case { State: AttachState.Unreachable }: return new(DaemonNotRunning);
            case { } status when !HasHandoff(status): return new(DaemonTooOld);
        }
        if (_snapshot is not { } snapshot) return new(null, Waiting: true);
        if (!ServerIdentity.SameServer(snapshot.Daemon.ServerUrl, _appServerUrl)) return new(DaemonOnAnotherServer);
        if (!HasAvailableHarness(_choices.Harnesses)) return new(HomeViewModel.NoHarnessesNotice(null));

        if (_context is null) {
            var read = await _sessions.ReadHandoffContextAsync(_session.SessionId, ct);
            if (read is not { Outcome: ServerReadOutcome.Ok, Context: { } fetched })
                return new(read.Outcome switch {
                    ServerReadOutcome.Unauthorized => SignInToContinue,
                    _ => ContextUnavailable,
                });
            _context = fetched;
        }
        if (!_choicesSeeded) {
            _source ??= ReadSourceAsync();
            var source = await _source.WaitAsync(ct);
            _choices.Seed(source?.Model, source?.Effort, source?.PermissionMode);
            _choicesSeeded = true;
        }
        if (_context is not { RepoOwner: { Length: > 0 } owner, RepoName: { Length: > 0 } name } context)
            return new(NoRepository);
        // The daemon proves a checkout by its origin, which a repository with no remote does not have.
        if (LocalRepository.IsLocal(owner)) return new(NoRemote);

        var candidates = await Task.Run(() => _candidateRoots(ct), ct);
        var checkouts = await _finder.FindAllAsync(owner, name, _session.Cwd, candidates, ct);
        if (checkouts.Count == 0) return new(NoCheckout(owner, name));

        var plan = new HandoffProbe.Plan(checkouts, owner, name, HandoffProbe.TargetFor(context, context.Branch ?? _session.Branch), context.SessionCommits);
        // A daemon without the offline probe would fetch, so it is asked nothing until Send.
        if (_attach is not { } attach || !HasLocalProbe(attach)) return new(null, Checkout: checkouts[0], Plan: plan);
        return await ProbeAsync(plan, localOnly: true, ct);
    }

    async Task<Evaluation> ProbeAsync(HandoffProbe.Plan plan, bool localOnly, CancellationToken ct) {
        var verdict = await HandoffProbe.ProbeAsync(plan, localOnly, (request, token) => Task.Run(() => _ops.ProbeHandoffAsync(request, token), token), ct);
        if (verdict.FetchError is { } detail) Console.Error.WriteLine($"kcap: hand-off {(localOnly ? "check" : "origin read")}: {detail}");
        var probed = verdict.Checkout is { } checkout ? plan with { Checkouts = [checkout] } : plan;
        return verdict switch {
            { Start: { } start } => new(null, start, verdict.Checkout, WorkWarningFor(verdict.Completeness, verdict.MissingCommits),
                Plan: probed, FromOrigin: !localOnly),
            { NeedsOrigin: true } => new(null, Checkout: verdict.Checkout, Plan: probed),
            _ => new(ReasonFor(verdict.Refusal, plan, verdict.Checkout), OriginFailed: verdict.OriginFailed),
        };
    }

    static string ReasonFor(string? refusal, HandoffProbe.Plan? plan, string? checkout) => refusal switch {
        HandoffProbe.NoCheckout         => NoCheckout(plan!.Owner, plan.Name),
        HandoffProbe.NotAllowed         => NotAllowed(checkout!),
        HandoffProbe.InvalidTarget      => InvalidTarget,
        HandoffProbe.CheckoutUnreadable => CheckoutUnreadable,
        HandoffProbe.OriginSignIn       => OriginSignInNeeded,
        HandoffProbe.OriginTimedOut     => OriginTimedOut,
        HandoffProbe.OriginOffline      => OriginOffline,
        HandoffProbe.OriginUnreadable   => OriginUnreadable,
        _                               => ProbeFailed,
    };

    /// The hand-off's one read of origin, made when the user sends. Origin's answer is what launches, even
    /// when it has moved on from the start this machine named.
    async Task<bool> CheckOriginAsync(HandoffProbe.Plan plan) {
        _checkingOrigin = true;
        Evaluation result;
        try {
            result = await ProbeAsync(plan, localOnly: false, _shutdown);
        } catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) {
            return false;
        } finally {
            _checkingOrigin = false;
        }
        if (_disposed) return false;
        // Send stays enabled, so a sign-in fixed meanwhile is one click away.
        if (result.OriginFailed || result.Reason == ProbeFailed) {
            Error = result.Reason;
            return false;
        }
        Show(result);
        return result.Reason is null;
    }

    static bool HasAvailableHarness(IReadOnlyList<HarnessOption> options) => options.Any(o => o.Available);

    async Task<IReadOnlySet<string>?> FeaturesAsync(CancellationToken ct) {
        if (_features is { Count: > 0 } known) return known;
        if (await _launch.GetLaunchFeaturesAsync(ct) is not { } read) return null;
        return _features = read;
    }

    /// Whether the session can be resumed here, by <see cref="ResumeInPlace"/>. Undecided says why that is not known yet:
    /// the server or the daemon did not answer, or the session is still running or held elsewhere, which nothing else
    /// re-checks while both stay connected.
    async Task<(bool Offered, string? Undecided)> CheckResumeAsync(CancellationToken ct) {
        if (_drafts.ResumeFailed(_session.SessionId)) return (false, null);
        var refusal = await ResumeInPlace.RefusalAsync(
            _session, _localMachineId?.Invoke(), token => _serverConnected ? FeaturesAsync(token) : Task.FromResult<IReadOnlySet<string>?>(null),
            _attach, _snapshot?.Daemon.ServerUrl, _appServerUrl,
            (request, token) => Task.Run(() => _ops.ProbeResumeAsync(request, token), token), ct);
        return (refusal is null, refusal switch {
            ResumeInPlace.Unknown              => ProbeFailed,
            ResumeInPlaceRefusals.SourceActive => StillActive,
            HandoffFailureText.SourceReserved  => ContinuedElsewhere,
            _                                  => null,
        });
    }

    async Task SendAsync() {
        // Execute() does not gate on CanExecute.
        if (IsLaunching || IsResuming) return;
        IsLaunching = true;
        try {
            await (ResumesSession ? ResumeAsync() : HandOffAsync());
        } finally {
            IsLaunching = false;
            if (!_disposed) {
                var recheck = TakeBackFailed() || _recheckAfterLaunch;
                _recheckAfterLaunch = false;
                if (recheck) Recheck();
            }
        }
    }

    /// Launches and returns the agent's id. Null once a refusal is shown, or held for the source's next composer when
    /// this one went away during the call.
    async Task<string?> LaunchAsync(LaunchRequest request, HandoffDraft draft) {
        var sourceId = _session.SessionId;
        var launchEpoch = _laneEpoch;
        var outcome = await _launch.StartAsync(request, _shutdown);
        if (!outcome.Started) {
            var resumes = request.Resume is not null;
            string refusal;
            if (outcome.Unauthorized) {
                _onUnauthorized?.Invoke(launchEpoch);
                refusal = SignInToContinue;
            } else {
                refusal = resumes ? HandoffFailureText.ForResume(outcome.Error, launchAccepted: false) : HandoffFailureText.For(outcome.Error);
                if (resumes && HandoffFailureText.RulesOutResume(outcome.Error, launchAccepted: false)) _drafts.MarkResumeFailed(sourceId);
            }
            if (_disposed) _drafts.HoldFailed(sourceId, draft with { Error = refusal });
            else Error = refusal;
            // A refusal may be the source going away, which only a fresh context read shows.
            _context = null;
            _recheckAfterLaunch = true;
            return null;
        }
        // Accepted is spent, whatever comes back with it: a retry would start a second successor.
        if (!_disposed) {
            Error = null;
            ClearSent(draft);
        }
        if (HomeViewModel.NormalizeAgentId(outcome.AgentId) is { } agentId) return agentId;
        if (!_disposed) Error = HomeViewModel.UnusableIdMessage;
        return null;
    }

    /// Relaunches the session's own vendor in its own directory with the launcher's defaults. No placeholder:
    /// the view stays on the session, which turns live when the daemon's row for it replaces the server's.
    async Task ResumeAsync() {
        // The row can have changed since the check that offered this.
        if (_session is not { Cwd.Length: > 0, Vendor.Length: > 0 }) return;
        var sourceId = _session.SessionId;
        var draft = _choices.Capture(Text, []);
        if (await LaunchAsync(ResumeInPlace.Launch(_daemon.DaemonName, _session, draft.Text), draft) is not { } agentId) return;
        if (_drafts.HoldResume(sourceId, agentId, draft) == HandoffHold.Pending && !_disposed) ResumingAgent = agentId;
    }

    async Task HandOffAsync() {
        if ((ProbedStart is null && !StartsFromOrigin) || DisabledReason is not null || _plan is not { } plan
         || _choices.AccountPending) return;
        if (_choices.AccountRefusal is { } refusedAccount) {
            Error = _accountError = refusedAccount;
            return;
        }
        var account = _choices.CurrentAccount;
        if (!_originChecked && !await CheckOriginAsync(plan)) return;
        if (ProbedStart is not { } start || _checkout is not { } checkout || _choices.AccountPending) return;
        if (_choices.CurrentAccount != account) {
            Error = AccountMoved;
            return;
        }
        // The account can go while origin answers.
        if (_choices.AccountRefusal is { } refusedAfterOrigin) {
            Error = _accountError = refusedAfterOrigin;
            return;
        }
        var draft = _choices.Capture(Text, Tray.Snapshot());
        IReadOnlyList<string>? attachmentIds = null;
        if (draft.Attachments.Count > 0) {
            if (!CanAttachNow()) {
                Error = HomeViewModel.AttachHintFor(_serverConnected, false);
                return;
            }
            var uploadEpoch = _laneEpoch;
            UploadOutcome upload;
            try { upload = await _uploader.UploadAsync(draft.Attachments, _shutdown); }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return; }
            if (upload.Kind == UploadKind.Unauthorized) _onUnauthorized?.Invoke(uploadEpoch);
            var uploadError = upload.Kind switch {
                UploadKind.Uploaded => null,
                UploadKind.Unauthorized => HomeViewModel.SignInToAttach,
                _ => upload.FailureText,
            };
            if (_disposed) {
                _drafts.HoldFailed(_session.SessionId, draft with { Error = uploadError });
                return;
            }
            if (uploadError is not null) { Error = uploadError; return; }
            // The probed start and the captured vendor are stale once a check was deferred.
            if (_recheckAfterLaunch) {
                Error = ChangedDuringUpload;
                return;
            }
            // The upload is long enough for the daemon to have restarted without attachments.
            if (!CanAttachNow()) {
                Error = HomeViewModel.AttachHintFor(_serverConnected, false);
                return;
            }
            attachmentIds = upload.Ids;
        }
        if (_choices.AccountErrorFor(draft) is { } accountError) {
            if (_disposed) _drafts.HoldFailed(_session.SessionId, draft with { Error = accountError });
            else Error = _accountError = accountError;
            return;
        }

        var request = new LaunchRequest(
            _daemon.DaemonName, checkout, draft.Vendor, draft.Text, draft.Model, draft.Effort,
            HostedHarnessCatalog.PermissionModeFor(draft.Vendor, draft.PermissionMode!), attachmentIds,
            HostedHarnessCatalog.CodexPostureFor(draft.Vendor, draft.CodexPosture!.Sandbox, draft.CodexPosture.Approval),
            Handoff: start with { SourceSessionId = _session.SessionId }, AccountId: draft.Account?.Id);
        // Captured before the call: a navigation while it is in flight must keep the launch from opening.
        var generation = _navigationGeneration();
        if (await LaunchAsync(request, draft) is not { } agentId) return;

        var sourceId = _session.SessionId;
        var title = string.IsNullOrWhiteSpace(_session.Title) ? ShortId(sourceId) : _session.Title.Trim();
        var presentation = new PinPresentation(null, _session.Owner?.DisplayName, _session.Owner?.AvatarUrl);
        var closeFailedLaunch = _closeFailedLaunch;
        var reopenSource = _reopenSource;
        var notifier = _notifier;
        var navigationGeneration = _navigationGeneration;
        // The generation the placeholder's open left; null when the open was refused.
        int? openedUnder = null;
        var hold = _drafts.Hold(sourceId, agentId, draft, reason => {
            // Read before the close, which is itself a navigation. Only a user still on the
            // placeholder is taken back; anyone else is told where the draft went.
            var stillThere = openedUnder is { } opened && navigationGeneration() == opened;
            closeFailedLaunch(agentId);
            var notice = NotStartedNotice(title, reason);
            // A close that left the generation alone closed nothing: the workspace holds another session.
            if (stillThere && navigationGeneration() != openedUnder) _ = ReopenOrNotifyAsync(reopenSource, sourceId, presentation, notifier, notice);
            else notifier.Notify(notice);
        });
        if (hold == HandoffHold.AlreadyFailed) return;

        if (hold == HandoffHold.Pending)
            _directory?.AddPlaceholder(agentId, draft.Vendor, checkout, AgentRow.TitleFromPrompt(draft.Text), draft.Model);
        var opens = _navigationGeneration() == generation;
        _openSessionIfCurrent(agentId, AgentOrigin.Local, generation);
        if (opens) openedUnder = _navigationGeneration();
    }

    bool CanAttachNow() =>
        HomeViewModel.CanAttachTo(_serverConnected, _attach?.Capabilities, [], null, _daemon.DaemonName, remote: false);

    /// Only what the launch sent: text typed and files staged while it was in flight are the next one's.
    void ClearSent(HandoffDraft draft) {
        if (Text == draft.Text) Text = "";
        Tray.RemoveAll([.. draft.Attachments.Select(f => f.Id)]);
    }

    public static string NotStartedNotice(string title, string reason) =>
        $"Couldn't continue {HandoffOutcomeRow.Fold(title)}: {reason.TrimEnd('.')}. Your message is back in that session.";

    static string ShortId(string sessionId) => sessionId.Length > 8 ? sessionId[..8] : sessionId;

    static async Task ReopenOrNotifyAsync(
            Func<string, PinPresentation, Task<bool>> reopen, string sessionId, PinPresentation presentation,
            IAppNotifier notifier, string notice) {
        bool opened;
        try {
            opened = await reopen(sessionId, presentation);
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: hand-off reopen: {ex.Message}");
            opened = false;
        }
        if (!opened) notifier.Notify(notice);
    }

    /// Re-checks even with no draft to return: a refusal that holds only for now can bring the resume back.
    void OnLaunchFailed() {
        if (_disposed) return;
        if (!IsLaunching) TakeBackFailed();
        Recheck();
    }

    /// Takes back the draft of a failed launch from this source, an earlier one's included, and ends a resume whose
    /// hold has settled. The hold is read after the take: one that settles in between is published again.
    bool TakeBackFailed() {
        var failed = _drafts.TakeFailed(_session.SessionId);
        if (failed is not null) Apply(failed);
        if (ResumingAgent is { } agent && !_drafts.IsHolding(agent)) ResumingAgent = null;
        return failed is not null;
    }

    /// Text typed since the launch stays, with the returned prompt after it. Files past the tray's
    /// limit wait as a failed draft, which the end of the next launch takes back.
    void Apply(HandoffDraft draft) {
        Text = HandoffDraft.JoinText(Text, draft.Text);
        var returned = draft.Attachments.Where(f => Tray.Items.All(staged => staged.Id != f.Id)).ToList();
        var fits = Tray.FreeSlots;
        if (Tray.Count == 0 && returned.Count <= fits) Tray.Restore(returned);
        else Tray.AddAll(returned[..Math.Min(fits, returned.Count)]);
        _choices.Restore(draft);
        Error = draft.Error ?? Error;
        if (returned.Count <= fits) return;
        var waiting = returned[fits..];
        _drafts.KeepFailed(_session.SessionId, draft with { Text = "", Attachments = waiting, Error = null });
        var note = $"{waiting.Count} more files come back once this message is sent ({AttachmentTray.CapReason})";
        Error = Error is null ? note : $"{Error.TrimEnd('.')}. {note}";
    }

    /// The listing row a session-only workspace was built from, as the composer reads it.
    public static RepoSessionDto SourceOf(AgentRow row) => new() {
        SessionId = row.SessionId ?? row.Id, Status = row.IsEndedSession ? "ended" : "active",
        Vendor = row.Vendor, Title = row.Title, Cwd = row.WorktreePath ?? row.RepoPath, Branch = row.Branch,
        Owner = row.OwnerUserId is { } owner ? new() { UserId = owner, DisplayName = row.OwnerName, AvatarUrl = row.OwnerAvatarUrl } : null,
        StartedAt = row.CreatedAt, LastActivityAt = row.LastActivityAt ?? row.CreatedAt, EndedAt = row.EndedAt,
        Recording = row.Recording,
    };

    internal bool IsDisposedForTesting => _disposed;

    static bool HasHandoff(AttachStatus status) =>
        status.State == AttachState.Connected && status.Capabilities?.Contains(HandoffWire.Capability) == true;

    static bool HasLocalProbe(AttachStatus status) =>
        status.State == AttachState.Connected && status.Capabilities?.Contains(HandoffWire.LocalProbeCapability) == true;

    static bool HasResume(AttachStatus status) => ResumeInPlace.CanResume(status);

    async Task<ActivitySessionDto?> ReadSourceAsync() {
        var summary = await _sessions.ReadSummaryAsync(_session.SessionId, _shutdown);
        return summary is { Outcome: ServerReadOutcome.Ok, Session: { } source } ? source : null;
    }

    /// Only commits known to be missing: the daemon cannot rule out unpushed work, so its other answers say
    /// nothing about this session, and the hand-off prompt has the new agent compare the code itself.
    static string? WorkWarningFor(string? completeness, IReadOnlyList<string>? missingCommits) =>
        completeness == nameof(HandoffCompleteness.PartlyMissing)
            ? $"Part of the session's work is missing: {missingCommits?.Count ?? 0} commits"
            : null;

    public void Dispose() {
        if (_disposed) return;
        // A launch in flight settles its own draft; anything else typed or staged waits for the next composer,
        // including a draft whose launch is still waiting on origin, which has captured nothing yet.
        if (_initialized && (!IsLaunching || _checkingOrigin) && (Text.Length > 0 || Tray.Count > 0))
            _drafts.KeepUnsent(_session.SessionId, _choices.Capture(Text, Tray.Snapshot()));
        _disposed = true;
        _evaluation?.Cancel();
        _evaluation?.Dispose();
        _evaluation = null;
        _disposables.Dispose();
        SendCommand.Dispose();
    }
}
