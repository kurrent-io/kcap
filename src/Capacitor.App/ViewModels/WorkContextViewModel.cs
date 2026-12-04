using System.ComponentModel;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia.Collections;
using Capacitor.App.Services;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.App.Views;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.PullRequests.Readers;
using Capacitor.Cli.Core.WorkItems;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// The work-context sidebar for one session: facts from the daemon's dto, the work item from the
/// server. Ctor-scoped; TeardownAsync is the one exit.
///
/// The session id is the read's identity. A lease owns one id, its cancellation and its pending
/// read; a result applies only for the current lease, every lease is kept until its read settles
/// so teardown can await them all, and every lease transition happens on the UI thread.
public sealed partial class WorkContextViewModel : ReactiveObject {
    PullRequestContextViewModel? _pullRequests;
    public PullRequestContextViewModel? PullRequests {
        get => _pullRequests;
        internal set {
            _pullRequests = value;
            if (value is not null) {
                value.PropertyChanged += OnPullRequestChanged;
                _disposables.Add(Disposable.Create(() => value.PropertyChanged -= OnPullRequestChanged));
            }
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(IsStale));
            RebuildLinks();
            RaisePlanProgress();
        }
    }
    public bool ShowsLegacyLinks => PullRequests is null;

    /// The group's agents, whose sessions the pane opens; null where the workspace follows no group. The crew bar above
    /// the composer shows them.
    public GroupParticipantsViewModel? Participants {
        get;
        internal set {
            if (field is { } previous) previous.LinkedSessionOpened -= OnLinkedSessionOpened;
            field = value;
            if (value is not null) value.LinkedSessionOpened += OnLinkedSessionOpened;
            this.RaisePropertyChanged();
        }
    }

    /// The "Bring in another agent" card of a solo hosted session; null where the session cannot take another agent.
    public BringInAgentViewModel? BringIn { get; internal set => this.RaiseAndSetIfChanged(ref field, value); }

    /// (sessionId, title): a participant's own session, which the workspace shows read-only in place of the chat.
    public event Action<string, string>? LinkedSessionOpened;

    void OnLinkedSessionOpened(string sessionId, string title) => LinkedSessionOpened?.Invoke(sessionId, title);
    public PullRequestRepository? PrimaryRepository {
        get;
        private set {
            var changed = value is not null && value != field;
            field = value;
            if (changed) PullRequests?.PrimaryRepositoryChanged();
        }
    }
    internal static readonly TimeSpan PollInterval = WorkContextTiming.PollInterval;
    internal const double CompactThreshold = 80;
    internal static readonly TimeSpan CompactPollInterval = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan CompactPollLimit = TimeSpan.FromMinutes(2);
    static readonly IReadOnlyList<HarnessOption> DefaultHarnessOptions = HostedHarnessCatalog.Build(null);

    internal const string WaitingNote      = "Work context appears when the session starts.";
    internal const string LoadingNote      = "Loading work context…";
    internal const string NoWorkItemNote   = "No work item yet. Ask the agent to link this session to an issue or task.";
    internal const string NoRepositoryNote = "No repository on this session, so a work item cannot attach.";
    internal const string SignedOutNote    = "Sign in to see the work context.";
    internal const string NotInPlanNote    = "Work items are not in this workspace's plan.";
    internal const string UnreachableNote  = "Couldn’t load work details. Try again.";

    readonly bool _isRemote;
    readonly ModelHost _modelHost;
    SessionModelCatalog _models = SessionModelCatalog.Empty;
    readonly IWorkContextSource _source;
    readonly SingleFlightReader<string, WorkContextRead> _reader;
    readonly SingleFlightReader<(string? Path, string? Reported), string> _branchReader;
    readonly IUrlOpener _opener;
    readonly TimeProvider _time;
    readonly Action<string>? _openWorkItem;
    readonly SessionRuns _runs;
    readonly Func<bool> _canSendToAgent;
    readonly Func<string, Task<bool>> _sendToAgent;
    readonly Func<bool> _canDraftForAgent;
    readonly Action<string> _draftForAgent;
    readonly BehaviorSubject<bool> _canOpenWorkItem = new(false);
    readonly CompositeDisposable _disposables = new();
    ITimer? _timer;
    bool _tornDown;
    bool _serverDown;
    bool _compactPending;
    long _compactStartedAt;
    AgentStatusDto? _dto;

    public string Repository { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "—";
    string? _repositoryPath;
    public string? RepositoryPath {
        get => _repositoryPath;
        private set {
            this.RaiseAndSetIfChanged(ref _repositoryPath, value);
            this.RaisePropertyChanged(nameof(CanCopyRepository));
        }
    }
    public bool CanCopyRepository => !string.IsNullOrEmpty(_repositoryPath);
    public string Worktree { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "—";
    string? _worktreePath;
    public string? WorktreePath {
        get => _worktreePath;
        private set {
            this.RaiseAndSetIfChanged(ref _worktreePath, value);
            this.RaisePropertyChanged(nameof(CanCopyWorktree));
        }
    }
    public bool CanCopyWorktree => !string.IsNullOrEmpty(_worktreePath);
    string _branch = "—";
    public string Branch {
        get => _branch;
        private set {
            this.RaiseAndSetIfChanged(ref _branch, value);
            this.RaisePropertyChanged(nameof(CanCopyBranch));
        }
    }
    public bool CanCopyBranch => _branch != "—";
    public string Harness { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "—";

    /// The session's agent, as a vendor token; null until the session reports one.
    public string? AgentVendor { get; private set; }
    public string Tokens { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = SessionFactText.Unknown;
    public string TokenTotal {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasTokens));
        }
    } = SessionFactText.Unknown;
    public bool HasTokens => TokenTotal != SessionFactText.Unknown;
    public string Cost { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = SessionFactText.Unknown;
    ContextGaugeReading? _contextGauge;
    /// How full the context window is; null when the server reports no reading.
    public ContextGaugeReading? ContextGauge {
        get => _contextGauge;
        private set {
            if (_contextGauge == value) return;
            this.RaiseAndSetIfChanged(ref _contextGauge, value);
            this.RaisePropertyChanged(nameof(HasContextGauge));
            RaiseUsageSummary();
        }
    }
    public bool HasContextGauge => _contextGauge is not null;
    /// Whether there is any usage figure to show outside the pane.
    public bool HasUsage => _contextGauge is not null || HasCost || HasTokens;
    public bool HasCost => Cost != SessionFactText.Unknown;
    /// "80% · $6.03": the context gauge's percentage and the cost, whichever are known.
    /// Tokens alone stand in when neither is known.
    public string UsageHeadline =>
        _contextGauge is null && !HasCost
            ? HasTokens ? $"{TokenTotal} tokens" : ""
            : string.Join(" · ", new[] { _contextGauge?.PercentText, HasCost ? Cost : null }.Where(part => part is not null));
    /// The title bar's usage tooltip: the context window first, then cost and tokens on labelled rows.
    public KcapTip UsageTip {
        get {
            var gauge = _contextGauge;
            var known = gauge?.Fraction is not null;
            KcapTipDetail[] rows = KcapTipDetail.Present(
                KcapTipDetail.Note(gauge?.Note),
                KcapTipDetail.Field("Cost", HasCost ? $"{Cost}, estimated from list prices" : null),
                KcapTipDetail.Field("Tokens", HasTokens ? $"{TokenTotal} ({Tokens})" : null));
            return gauge is null
                ? new KcapTip("Usage", Details: rows)
                : new KcapTip(gauge.Heading, known ? $"{gauge.PercentText} used" : gauge.Detail, Details: rows) {
                    StateDetail = known ? gauge.Detail : null,
                };
        }
    }
    /// The usage in one line, for the title bar's accessible name.
    public string UsageSummary => (_contextGauge, HasCost) switch {
        ({ } gauge, true)  => $"{gauge.Description}. Estimated cost {Cost}",
        ({ } gauge, false) => gauge.Description,
        (null, true)       => $"Estimated cost {Cost}",
        _ when HasTokens   => $"{TokenTotal} tokens, {Tokens}",
        _                  => "No usage yet",
    };
    public bool CurrentContextWarns => IsLive && ContextPercent >= CompactThreshold;
    public bool ShowsCompact =>
        CurrentContextWarns && _stats?.AwaitingContextReading != true && !_compactPending
        && _dto is { Vendor: var vendor } && (vendor.Equals("claude", StringComparison.OrdinalIgnoreCase) || vendor.Equals("codex", StringComparison.OrdinalIgnoreCase))
        && _canSendToAgent();
    public ReactiveCommand<Unit, Unit> CompactCommand { get; }

    SessionStatsDto? _stats;
    bool IsLive => _dto is not null && !SessionStatusDots.IsTerminal(_dto.Status);
    double? ContextPercent => SessionFactText.CurrentContextPercent(_stats);

    public string Created { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = SessionFactText.Unknown;
    public string Updated { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = SessionFactText.Unknown;
    public string SessionSharing { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = SessionFactText.Unknown;
    public string AgentSharing { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = SessionFactText.Unknown;
    string _sessionIdText = "resolving…";
    public string SessionIdText {
        get => _sessionIdText;
        private set {
            this.RaiseAndSetIfChanged(ref _sessionIdText, value);
            this.RaisePropertyChanged(nameof(SessionIdDisplay));
            this.RaisePropertyChanged(nameof(CanCopySessionId));
        }
    }
    /// Head and tail of a long id, so a 32-hex session id stays one line in the 320px pane.
    public string SessionIdDisplay => MiddleTruncate(_sessionIdText);
    public bool CanCopySessionId => _sessionIdText.Length > 0 && _sessionIdText != "resolving…";

    /// The session's subagents, shared with the chat tab; a session-local fact like the ones
    /// under SESSION, so it renders in every pane phase. Background commands are listed above the
    /// composer instead.
    public IAvaloniaReadOnlyList<RunRow> Subagents => _runs.Agents;
    public bool HasSubagents => _runs.Agents.Count > 0;
    /// What the collapsed section lists.
    public IAvaloniaReadOnlyList<RunRow> RunningSubagents => _runs.RunningAgents;
    public bool HasRunningSubagents => _runs.RunningAgents.Count > 0;
    public string SubagentsHeader {
        get {
            var running = _runs.RunningAgents.Count;
            var total = _runs.Agents.Count;
            return running switch {
                0                     => $"{total}",
                var r when r == total => $"{r} running",
                var r                 => $"{r} of {total} running",
            };
        }
    }

    static readonly RunState[] RunCountOrder =
        [RunState.Running, RunState.Done, RunState.Failed, RunState.Stopped];

    /// What the collapsed header shows: one entry per state something is in, so the numbers
    /// add up to the list.
    public IReadOnlyList<RunCount> SubagentCounts =>
        [.. RunCountOrder.Select(state => new RunCount(state, _runs.Agents.Count(row => row.State == state))).Where(c => c.Count > 0)];

    /// A subagent row the user chose to read; the workspace opens its transcript in place of the chat.
    public event Action<RunRow>? RunOpened;

    public ReactiveCommand<RunRow, Unit> OpenRunCommand { get; }

    /// The plan the session works from. Server-derived, and read on its own lease so a slow plan
    /// read never holds the work item back.
    public PlanSectionViewModel Plan { get; }

    void RefreshRuns() {
        this.RaisePropertyChanged(nameof(HasSubagents));
        this.RaisePropertyChanged(nameof(HasRunningSubagents));
        this.RaisePropertyChanged(nameof(SubagentsHeader));
        this.RaisePropertyChanged(nameof(SubagentCounts));
    }

    internal static string MiddleTruncate(string value, int head = 8, int tail = 8) {
        if (value.Length <= head + tail + 1) return value;
        return string.Concat(value.AsSpan(0, head), "…", value.AsSpan(value.Length - tail));
    }

    public WorkContextPhase Phase => _card.Phase;

    public bool HasWorkspaceNotice {
        get;
        set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(PhaseNote));
        }
    }

    public string PhaseNote => HasWorkspaceNotice && Phase is WorkContextPhase.WaitingForSession or WorkContextPhase.SessionUnknown
        ? "" : Phase switch {
        WorkContextPhase.WaitingForSession or WorkContextPhase.SessionUnknown => WaitingNote,
        WorkContextPhase.Loading     => LoadingNote,
        WorkContextPhase.NoWorkItem  => _dto?.RepoPath is null && _storedRepository is null ? NoRepositoryNote : NoWorkItemNote,
        WorkContextPhase.SignedOut   => SignedOutNote,
        WorkContextPhase.NotInPlan   => NotInPlanNote,
        WorkContextPhase.Unreachable => UnreachableNote,
        _                            => "",
    };

    public bool IsReady     => Phase == WorkContextPhase.Ready;
    public bool ShowsSignIn => Phase == WorkContextPhase.SignedOut;
    public bool ShowsRetry  => Phase == WorkContextPhase.Unreachable;

    void OnPullRequestChanged(object? sender, PropertyChangedEventArgs e) {
        if (e.PropertyName is nameof(PullRequestContextViewModel.MergedPullRequests)) RaisePlanProgress();
        if (e.PropertyName is nameof(PullRequestContextViewModel.HasChoice)
            or nameof(PullRequestContextViewModel.HasNotice)
            or nameof(PullRequestContextViewModel.HasReaderNote)
            or nameof(PullRequestContextViewModel.HasPullRequest)
            or nameof(PullRequestContextViewModel.HasListed))
            RaiseRelated();
        if (e.PropertyName == nameof(PullRequestContextViewModel.HasStaleOverview))
            this.RaisePropertyChanged(nameof(IsStale));
    }

    string? _reportedBranch;
    /// The summary's branch, for a remote row whose listing carries none: the listing keeps the
    /// branch first seen with the repository, the primary repository row a later one.
    string? _storedBranch;
    /// The summary's repository name, for a remote row whose listing carries no cwd.
    string? _storedRepository;
    /// The summary's model, for a row that carries none: the server's session listing has no model, so an
    /// ended session would otherwise read as Default whatever it ran on.
    string? _storedModel;

    void ResolveRepository(string? repoPath) =>
        Repository = repoPath is null && _isRemote && _storedRepository is { } stored ? stored : RepoLabel.Leaf(repoPath);

    // The daemon reports the branch the worktree was cut on; HEAD knows a switch made since.
    void ResolveBranch(bool refresh = false) {
        if (_isRemote) {
            Branch = FirstNonBlank(_reportedBranch, _storedBranch) ?? "—";
            return;
        }
        var state = (Path: WorktreePath, Reported: _reportedBranch);
        if (_branchReader.HasCurrent && _branchReader.CurrentState == state) {
            if (refresh) _branchReader.Refresh();
            return;
        }
        Branch = string.IsNullOrWhiteSpace(_reportedBranch) ? "—" : _reportedBranch;
        _branchReader.Switch(state);
    }

    public bool IsStale => _card.IsStale || _pullRequests?.HasStaleOverview == true;
    public bool IsReading {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            if (!value) IsRefreshing = false;
            this.RaisePropertyChanged(nameof(RefreshTip));
            this.RaisePropertyChanged(nameof(ShowsReadProgress));
        }
    }
    /// A refresh someone asked for, still reading; the 30s poll runs without it.
    public bool IsRefreshing {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(RefreshTip));
            this.RaisePropertyChanged(nameof(ShowsReadProgress));
        }
    }
    /// A read someone is waiting on: the first one, or a refresh they asked for. The poll re-reads behind the
    /// note already shown; animating a bar for each one keeps an idle window rendering every 30 seconds.
    public bool ShowsReadProgress => IsReading && (IsRefreshing || Phase is WorkContextPhase.Loading);
    // Subject, not WhenAnyValue — same RxAppBuilder init trap as SessionRailViewModel.SelectedSessionKey.
    readonly BehaviorSubject<bool> _hasSessionChanges = new(false);
    public bool HasSession {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            _hasSessionChanges.OnNext(value);
            this.RaisePropertyChanged(nameof(RefreshTip));
        }
    }

    /// Until the daemon reports the agent, every session fact and the requester are placeholders.
    public bool HasAgent { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// Tip on the header refresh control — bound with ShowOnDisabled so a greyed icon still explains itself.
    public string RefreshTip => HasSession
        ? IsRefreshing ? "Refreshing…" : "Reloads the work item, its pull requests and the plan"
        : "Waiting for the session ID";

    public static string RefreshShortcutCaption =>
        RefreshShortcut.FromTerminalLabel is { } fromTerminal
            ? $"Refresh this work · {RefreshShortcut.Label} or {fromTerminal}"
            : $"Refresh this work · {RefreshShortcut.Label}";

    /// The Artefacts tab's model, when this pane's workspace has one; the pane switches and
    /// refreshes its session beside the plan's.
    public ArtefactsTabViewModel? Artefacts { get; }

    public ReactiveCommand<Unit, Unit> RefreshCommand { get; }
    /// The item's own page in the web UI; enabled once a read has named the item.
    public ReactiveCommand<Unit, Unit> OpenWorkItemCommand { get; }
    public ReactiveCommand<Unit, Unit> SignInCommand { get; }

    internal TimeProvider Time => _time;

    /// Test-only seam: the current lease's read, or the last one started.
    internal Task? PendingReadForTesting => _reader.PendingReadForTesting;

    public WorkContextViewModel(
            IObservable<AgentStatusDto?> presence, IWorkContextSource source, TimeProvider time, IUrlOpener opener,
            SessionRuns runs, Action? requestSignIn = null, IObservable<Unit>? signInCompleted = null,
            Action<string>? openWorkItem = null, IPlanSource? plans = null, PlanActivity? planActivity = null,
            ArtefactsTabViewModel? artefacts = null, bool isRemote = false,
            IObservable<ServerLaneStatus>? serverLane = null, Func<bool>? canSendToAgent = null,
            Func<string, Task<bool>>? sendToAgent = null, Func<bool>? canDraftForAgent = null,
            Action<string>? draftForAgent = null, IObservable<SessionModelCatalog>? models = null, ModelHost? modelHost = null,
            WorkContextLayout? layout = null) {
        _isRemote = isRemote;
        _modelHost = modelHost ?? (isRemote ? ModelHost.Unknown : ModelHost.Local);
        _canSendToAgent = canSendToAgent ?? (() => false);
        _sendToAgent = sendToAgent ?? (_ => Task.FromResult(false));
        _canDraftForAgent = canDraftForAgent ?? (() => false);
        _draftForAgent = draftForAgent ?? (_ => { });
        _layout = layout ?? new WorkContextLayout();
        _source = source;
        _branchReader = new SingleFlightReader<(string? Path, string? Reported), string>(
            (state, ct) => Task.Run(() => {
                var branch = GitRepository.CurrentBranch(state.Path) ?? state.Reported;
                return string.IsNullOrWhiteSpace(branch) ? "—" : branch;
            }, ct),
            _ => string.IsNullOrWhiteSpace(_reportedBranch) ? "—" : _reportedBranch,
            branch => Branch = branch,
            "checkout branch",
            UiReads.Post);
        _reader = new SingleFlightReader<string, WorkContextRead>(
            _source.ReadAsync,
            ex => WorkContextRead.Of(WorkContextReadKind.Unreachable, ex.Message),
            Apply,
            "work context",
            UiReads.Post,
            reading => IsReading = reading,
            cached: _source.Cached);
        Plan = new PlanSectionViewModel(plans, planActivity ?? new PlanActivity(), time);
        Plan.PropertyChanged += OnPlanProgressChanged;
        _disposables.Add(Disposable.Create(() => Plan.PropertyChanged -= OnPlanProgressChanged));
        Artefacts = artefacts;
        _opener = opener;
        _time = time;
        _openWorkItem = openWorkItem;
        _runs = runs;
        _runs.Changed += RefreshRuns;
        InitializeProjections();
        OpenRunCommand = ReactiveCommand.Create<RunRow>(row => { if (row.CanOpen) RunOpened?.Invoke(row); });
        _disposables.Add(OpenRunCommand);
        _disposables.Add(_hasSessionChanges);
        _disposables.Add(_canOpenWorkItem);

        // The pane's one refresh: the linked pull requests reload with the work item. Enabled for
        // any known session id. A click while a read is in flight queues one follow-up
        // (RefreshPending) instead of disabling the control — a greyed icon looked broken and ate
        // the click with no feedback.
        RefreshCommand = ReactiveCommand.Create(
            () => {
                ResolveBranch(refresh: true);
                PullRequests?.Refresh();
                Plan.Refresh();
                Artefacts?.Refresh();
                if (!_reader.HasCurrent) return;
                IsRefreshing = true;
                _reader.Refresh();
            },
            _hasSessionChanges);
        _disposables.Add(RefreshCommand);
        OpenWorkItemCommand = ReactiveCommand.Create(
            () => { if (WorkContextIds.ValidWorkItemId(PrimaryId) is { } id) _openWorkItem?.Invoke(id); },
            _canOpenWorkItem);
        _disposables.Add(OpenWorkItemCommand);
        SignInCommand = ReactiveCommand.Create(() => { requestSignIn?.Invoke(); });
        _disposables.Add(SignInCommand);
        CompactCommand = ReactiveCommand.CreateFromTask(CompactAsync);
        _disposables.Add(CompactCommand);

        presence.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(OnDto).DisposeWith(_disposables);
        models?.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(catalog => {
            _models = catalog;
            if (!_tornDown && _dto is { } dto) RefreshHarness(dto);
        }).DisposeWith(_disposables);
        if (serverLane is not null) {
            // Only an attempt nothing answered is evidence the server is down; a read in flight then ends in the
            // unreachable state rather than loading for as long as the outage lasts.
            serverLane.Select(s => s is { State: ServerLaneState.Retrying, Failure: not null })
                .DistinctUntilChanged()
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(OnServerDown)
                .DisposeWith(_disposables);
            serverLane.Select(s => s.State).DistinctUntilChanged().Skip(1)
                .Where(state => state == ServerLaneState.Connected)
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(_ => Reconnected())
                .DisposeWith(_disposables);
        }
        signInCompleted?
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(_ => OnSignInCompleted())
            .DisposeWith(_disposables);
        _timer = time.CreateTimer(_ => RxSchedulers.MainThreadScheduler.Schedule(OnTick), null, PollInterval, PollInterval);
    }

    void OnDto(AgentStatusDto? dto) {
        if (_tornDown || dto is null) return;
        var previous = _dto;
        _dto = dto;
        RaiseCompactState();
        // The chat reads a local agent's transcript by its path and a remote one by its session id.
        if (Artefacts is not null) Artefacts.TranscriptKey = _isRemote ? dto.SessionId : dto.TranscriptPath;
        UpdateFacts(dto);
        HasAgent = true;
        this.RaisePropertyChanged(nameof(ShowsPeople));
        if (dto.SessionId is { Length: > 0 } id && !string.Equals(_reader.CurrentState, id, StringComparison.Ordinal))
            SwitchSession(id);
        else if (_isRemote && string.IsNullOrEmpty(dto.SessionId) && HasSession) {
            _reader.ClearCurrent();
            HasSession = false;
            IsReading = false;
            SessionIdText = "resolving…";
            PrimaryRepository = null;
            ClearServerProjections(WorkContextPhase.WaitingForSession);
            ApplySessionFacts(null);
            Plan.SwitchSession(null);
            Artefacts?.SwitchSession(null, null);
            _runs.Clear();
        }
        else if (_reader.HasCurrent && previous is not null
                 && ((dto.AwaitingInput == true && previous.AwaitingInput != true) || previous.Status != dto.Status))
            _reader.Refresh();
        this.RaisePropertyChanged(nameof(PhaseNote));
    }

    internal void AgentInputAvailabilityChanged() {
        if (_tornDown) return;
        RaiseCompactState();
        this.RaisePropertyChanged(nameof(CanAskAgent));
    }

    /// Whether a request to the session's agent, such as one about a bookmark, can be drafted in its composer.
    public bool CanAskAgent => _canDraftForAgent();

    // Requests are drafted rather than sent: the user reads them, can add what the bookmark leaves out, and sends.
    /// Drafts a request about a bookmark; false means nothing was drafted.
    public bool AskAbout(ChatBookmark bookmark, ChatBookmarkAsk ask) => Ask(ask.For(bookmark));

    /// Drafts one request to file every bookmark under a topic.
    public bool FileLooseEnds(ChatBookmarkGroup section) =>
        section is { Topic: { } topic, Bookmarks.Count: > 0 } && Ask(ChatBookmarkAskText.LooseEnds(topic.Label, section.Bookmarks));

    bool Ask(string text) {
        if (_tornDown || !CanAskAgent) return false;
        _draftForAgent(text);
        return true;
    }

    void RaiseCompactState() {
        this.RaisePropertyChanged(nameof(CurrentContextWarns));
        this.RaisePropertyChanged(nameof(ShowsCompact));
        ContextGauge = ContextGaugeReading.From(_stats, CurrentContextWarns);
    }

    void RaiseUsageSummary() {
        this.RaisePropertyChanged(nameof(HasUsage));
        this.RaisePropertyChanged(nameof(HasCost));
        this.RaisePropertyChanged(nameof(UsageSummary));
        this.RaisePropertyChanged(nameof(UsageHeadline));
        this.RaisePropertyChanged(nameof(UsageTip));
    }

    async Task CompactAsync() {
        if (_tornDown || !ShowsCompact) return;
        _compactPending = true;
        _compactStartedAt = _time.GetTimestamp();
        RaiseCompactState();
        bool sent;
        try { sent = await _sendToAgent("/compact"); }
        catch (Exception ex) {
            Console.Error.WriteLine($"kcap: compact send failed: {ex.Message}");
            sent = false;
        }
        if (_tornDown) return;
        if (!sent) {
            _compactPending = false;
            RaiseCompactState();
            return;
        }
        if (_compactPending) _timer?.Change(CompactPollInterval, CompactPollInterval);
    }

    void EndCompact() {
        if (!_compactPending) return;
        _compactPending = false;
        _timer?.Change(PollInterval, PollInterval);
        RaiseCompactState();
    }

    void UpdateFacts(AgentStatusDto dto) {
        ResolveRepository(dto.RepoPath);
        RepositoryPath = dto.RepoPath;
        var checkout = _isRemote ? dto.WorktreePath : CheckoutLabel.CheckoutPathFor(dto);
        WorktreePath = checkout;
        Worktree = checkout is null
            ? "—"
            : CheckoutLabel.Format(checkout, dto.RepoPath ?? "") + (dto.WorkLocation == WorkLocationText.Borrowed ? " · borrowed" : "");
        _reportedBranch = dto.Branch;
        ResolveBranch();
        var vendorLabel = HostedHarnessCatalog.LabelFor(DefaultHarnessOptions, dto.Vendor);
        RefreshHarness(dto);
        AgentVendor = dto.Vendor;
        if (!_reader.HasCurrent) SessionIdText = SessionIds.Canonical(dto.SessionId) ?? "resolving…";
        UpdateRequester(dto, vendorLabel);
    }

    void RefreshHarness(AgentStatusDto dto) =>
        Harness = $"{HostedHarnessCatalog.LabelFor(DefaultHarnessOptions, dto.Vendor)} · {_models.LabelFor(_modelHost, dto.Vendor, FirstNonBlank(dto.Model, _storedModel), dto.AccountId)}";

    void SwitchSession(string id) {
        HasSession = true;
        SessionIdText = SessionIds.Canonical(id) ?? id;
        PrimaryRepository = null;
        ClearServerProjections(WorkContextPhase.Loading);
        ApplySessionFacts(null);
        _reader.Switch(id);
        if (_serverDown && Phase == WorkContextPhase.Loading) ShowCard(_card with { Phase = WorkContextPhase.Unreachable });
        Plan.SwitchSession(id);
        Artefacts?.SwitchSession(id, _isRemote ? null : WorktreePath ?? RepositoryPath);
    }

    void OnServerDown(bool down) {
        if (_tornDown) return;
        _serverDown = down;
        Plan.SetServerDown(down);
        if (down && Phase == WorkContextPhase.Loading) ShowCard(_card with { Phase = WorkContextPhase.Unreachable });
    }

    void OnTick() {
        if (_tornDown) return;
        if (_compactPending && _time.GetElapsedTime(_compactStartedAt) >= CompactPollLimit) EndCompact();
        if (_dto is not null) ResolveBranch(refresh: true);
        Plan.Refresh();
        if (Artefacts is { IsShown: true } or { LastReadFailed: true }) Artefacts.Refresh();
        else Artefacts?.RefreshPages();
        _reader.StartIfIdle();
    }

    internal void Reconnected() {
        if (_tornDown) return;
        ForgetViewer();
        Plan.Refresh();
        Artefacts?.Refresh();
        _reader.Refresh();
    }

    void OnSignInCompleted() {
        if (_tornDown) return;
        ForgetViewer();
        Plan.Refresh();
        Artefacts?.Refresh();
        _reader.Refresh();
    }

    /// Applies one read for the current lease: the card merges in the client library, the session
    /// facts and link cards here.
    void Apply(WorkContextRead read) {
        // A plan-gated pane that holds session facts goes stale rather than blank.
        if (read.Kind == WorkContextReadKind.Unreachable && Phase == WorkContextPhase.NotInPlan && _hasSessionFacts) {
            ShowCard(_card with { IsStale = true });
            return;
        }
        var card = WorkContextCards.Apply(_card, read, SessionRequester());
        switch (read.Kind) {
            case WorkContextReadKind.SignedOut or WorkContextReadKind.SessionUnknown:
                ClearLinks();
                ApplySessionFacts(null);
                break;
            case WorkContextReadKind.NotInPlan:
                ClearLinks();
                // The plan gates work items only; a failed summary keeps the last session facts, stale.
                if (!read.SummaryFailed) ApplySessionFacts(read.Summary);
                else card = card with { IsStale = _hasSessionFacts };
                break;
            case WorkContextReadKind.Ready:
                // A failed summary keeps the last figures, marked stale with the rest of the pane.
                if (!read.SummaryFailed) ApplySessionFacts(read.Summary);
                break;
        }
        ShowCard(card, itemServed: read.Item is not null);
        if (read.Kind == WorkContextReadKind.Ready) ApplyLinks(read);
    }

    public async Task TeardownAsync() {
        if (_tornDown) return;
        _tornDown = true;
        _runs.Changed -= RefreshRuns;
        if (Participants is { } participants) participants.LinkedSessionOpened -= OnLinkedSessionOpened;
        _timer?.Dispose();
        _timer = null;
        _disposables.Dispose();
        await _reader.TeardownAsync();
        await _branchReader.TeardownAsync();
        await Plan.TeardownAsync();
    }
}
