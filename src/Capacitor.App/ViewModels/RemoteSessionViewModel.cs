using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.PullRequests;
using Capacitor.Telemetry.Catalog;
using Capacitor.Remote.Models;
using DynamicData;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

public enum RemoteSessionAccess { Connecting, Ready, Denied, Offline, NoSession }
public enum RemoteTab { Chat, Terminal, PullRequest, Artefacts }

/// The workspace for a row the app has no socket to: the header, the chat pane over the server's
/// stream — its cards included — Stop and Open in web. Access is the server's explicit signal,
/// Ready only after the watch and the chat join both succeeded, so an empty pane is "no rows
/// yet", never "not allowed". An ended session keeps its transcript while the lease's last
/// verdict stands.
public sealed class RemoteSessionViewModel : ReactiveObject, ISessionWorkspace {
    internal const string OriginChangedNote = "This agent is now hosted locally — open it from the rail";
    internal const string MissingNote = "The transcript is not available";
    /// The chat's read-only line for a live session no daemon hosts.
    public const string TerminalNote = "Running in a terminal · read-only here: answer it where it runs";
    /// The chat's read-only line for a flow participant parked between rounds.
    public const string ParkedNote = "Parked between review rounds · the flow resumes it for the next round";
    /// The chat's read-only line for a session the server lists as ended.
    public const string EndedNote = "This session has ended";

    readonly SessionAccessService _access;
    readonly CompositeDisposable _disposables = new();
    readonly ComposerDrafts? _drafts;
    readonly Func<AgentRow, HandoffComposerViewModel>? _handoffFactory;
    HandoffComposerViewModel? _handoff;
    readonly SerialDisposable _lease = new();
    readonly IUrlOpener _opener;
    readonly TimeProvider _time;
    readonly IPermissionService _permissions;
    readonly SubagentEventsReader? _readSubagent;
    readonly IServerLane _lane;
    readonly SessionEventsReader _readEvents;
    readonly SessionRuns _runs;
    // Never disposed, so a row revision landing after teardown cannot throw; the chat and its
    // cards unsubscribe from these when the pane is torn down.
    readonly BehaviorSubject<string?> _sessionIds;
    readonly BehaviorSubject<ChatSessionInfo> _session;
    readonly BehaviorSubject<AgentStatusDto?> _presence = new(null);
    /// The current lease's verdict, re-pointed whenever the lease moves; Unavailable in between.
    readonly BehaviorSubject<SessionAccessState> _accessStates = new(SessionAccessState.Unavailable);
    bool _workAccessDenied;
    string? _leasedSession;
    /// The chat keeps a session's rows when the row loses its session id, so only an agent that never
    /// had one shows its chat before a session.
    bool _hadSession;
    AgentRow _row;
    readonly BehaviorSubject<AgentRow> _rows;
    readonly RemoteTranscriptCache? _transcripts;
    readonly HeldMessagesViewModel? _held;
    readonly BehaviorSubject<string> _titles;
    string? _viewerSubject;

    public string AgentId { get; }
    public ChatTabViewModel Chat { get; }
    public WorkContextViewModel WorkContext { get; }
    public ReactiveCommand<Unit, Unit> OpenInWebCommand { get; }
    public ReactiveCommand<Unit, Unit> StopCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowChatCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowTerminalCommand { get; }

    /// Null for a harness with no PTY and for an attached agent; the server registry carries no terminal
    /// flag, so the vendor's family decides, exactly as it does for a local dto without one.
    public RemoteTerminalViewModel? Terminal { get; }
    public bool ShowsTerminalTab => Terminal is not null;
    public PullRequestContextViewModel? PullRequests { get; }
    public ReactiveCommand<Unit, Unit> ShowPullRequestCommand { get; }
    public bool ShowsPullRequestTab {
        get => field || IsPullRequestActive;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowsSurfaceSwitch));
        }
    }
    public void OpenPullRequest(PullRequestSubjectDto? subject = null) {
        if (PullRequests is null) return;
        if (subject is not null) PullRequests.SelectSubject(subject);
        ActiveTab = RemoteTab.PullRequest;
        if (!PullRequests.IsReading) PullRequests.Refresh();
    }

    public ArtefactsTabViewModel Artefacts { get; }
    public ReactiveCommand<Unit, Unit> ShowArtefactsCommand { get; }
    public bool ShowsArtefactsTab {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowsSurfaceSwitch));
        }
    }
    public bool ShowsSurfaceSwitch => ShowsTerminalTab || ShowsPullRequestTab || ShowsArtefactsTab;

    void PrefillComposer(string prompt) {
        Chat.Draft(prompt);
        // The prompt is in the session's own composer, which an open subagent or linked session would hide.
        CloseSubagent();
        CloseLinkedSession();
        ActiveTab = RemoteTab.Chat;
    }

    bool CanPrefillComposer() => Chat.ShowsComposer;

    /// The app's own move to the tab, which reports nothing; the tab commands are the user's.
    public void ShowArtefacts() { if (ShowsArtefactsTab) ActiveTab = RemoteTab.Artefacts; }

    /// <inheritdoc cref="ShowArtefacts"/>
    public void ShowTerminal() { if (ShowsTerminalTab) ActiveTab = RemoteTab.Terminal; }

    readonly DesktopUsage _usage;

    void Choose(RemoteTab tab) {
        if (ActiveTab == tab) return;
        ActiveTab = tab;
        _usage.TabViewed(tab switch {
            RemoteTab.Chat        => SessionTab.Chat,
            RemoteTab.Terminal    => SessionTab.Terminal,
            RemoteTab.PullRequest => SessionTab.PullRequest,
            _                     => SessionTab.Artefacts,
        }, IsSessionOnly ? AgentOpenOrigin.Server : AgentOpenOrigin.OtherMachine);
    }

    /// A chat card's Open: a declared document selects in the tab, a page link goes where the tab sends it.
    internal void OpenCard(ToolCard card) {
        if (card.DocumentPath is { } path) {
            if (Artefacts.OpenDocument(path)) return;
            if (Artefacts.HasDocumentOrOpenPage) { Artefacts.RequestOpen(); return; }
        }
        if (card.Url is { } url) Artefacts.OpenLink(url);
    }

    public string Title { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";

    public SessionTitleEditorViewModel TitleEditor { get; }

    public string RepoLabelText { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";

    public RemoteTab ActiveTab {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            if (value == RemoteTab.Chat) _held?.Refresh();
            RaiseTabProjections();
            Artefacts.IsShown = IsArtefactsActive;
            PullRequests?.SetReaderVisible(IsPullRequestActive);
        }
    } = RemoteTab.Chat;
    public bool IsChatActive => ActiveTab == RemoteTab.Chat;
    public bool IsTerminalActive => ActiveTab == RemoteTab.Terminal;
    public bool IsPullRequestActive => ActiveTab == RemoteTab.PullRequest;
    public bool IsArtefactsActive => ActiveTab == RemoteTab.Artefacts;

    // Stop's canExecute reads the ended flag here, not through this.WhenAnyValue: that call routes
    // through ReactiveUI's ObservableForProperty/RxAppBuilder global init, which only some other
    // code having built the app primes. Never disposed, so a set after teardown cannot throw.
    readonly BehaviorSubject<bool> _sessionEndedChanges = new(false);

    public bool SessionEnded {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(AccessNote));
            RaiseConnectionNotice();
            _sessionEndedChanges.OnNext(value);
        }
    }

    /// A row the server lists with no daemon behind it: the lease follows the session, not an
    /// agent's liveness, and there is nothing to stop, attach to or message.
    public bool IsSessionOnly => _row.Origin == AgentOrigin.Server;
    public bool ShowsStop => !IsSessionOnly;
    /// Stopping an attached agent removes the steering and leaves its session running.
    public string StopLabel => _row.IsAttached ? AttachedAgentCopy.DisconnectSteering : "Stop";

    /// Why the viewer may not stop this agent, when their rights are the reason.
    public string? StopRefusal { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    readonly ReplaySubject<Unit> _ended = new(1);
    public IObservable<Unit> Ended => _ended.Take(1);
    /// Every flip of SessionEnded: a hosted row's removal or terminal status, and a session-only
    /// row's end, which fires nothing on Ended.
    public IObservable<bool> SessionEndedChanges => _sessionEndedChanges.AsObservable();
    /// The session this workspace is on, as the row last named it.
    public string? SessionId => _sessionIds.Value;
    /// SessionId and every later change to it; the property raises no change notification.
    public IObservable<string?> SessionIds => _sessionIds.AsObservable();
    // A transient empty registry snapshot also removes a live row, so only a removal after an
    // accepted stop counts as an end. Either may arrive first.
    bool _stopAccepted;
    bool _seenLive;

    // Same reason as _sessionEndedChanges above: Stop's canExecute reads the flag through a subject.
    readonly BehaviorSubject<bool> _originChangedChanges = new(false);
    public IObservable<bool> OriginChangedChanges => _originChangedChanges.AsObservable();

    /// The local daemon has proven this row is its twin: the remote row is gone but the agent is
    /// not, so the window replaces this host with the local workspace for the same id.
    public bool OriginChangedToLocal {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(AccessNote));
            RaiseTabProjections();
            _originChangedChanges.OnNext(value);
        }
    }

    bool _hasEstablishedAccess;
    /// The session the artefacts last saw a grant for; a lease given back and taken again keeps it.
    string? _artefactsGrantSession;
    bool _connectionFailed;
    readonly LocalServerRecoveryViewModel? _localServer;
    public ReactiveCommand<Unit, Unit> RetryConnectionCommand { get; }
    public bool HasConnectionNotice => ConnectionNotice is not null;
    public SessionConnectionPresentation? ConnectionNotice => OriginChangedToLocal ? null : Access switch {
        RemoteSessionAccess.NoSession when !SessionEnded => SessionConnectionPresentation.Starting(
            "Waiting for the agent to register.", ShowsTerminalTab ? ShowTerminalCommand : null),
        RemoteSessionAccess.Connecting when !_hasEstablishedAccess => SessionConnectionPresentation.Connecting(),
        RemoteSessionAccess.Connecting or RemoteSessionAccess.Offline when _localServer is { IsLocalServer: true, IsStarting: true } =>
            SessionConnectionPresentation.LocalServerStarting(),
        RemoteSessionAccess.Offline when _connectionFailed && _localServer is { IsLocalServer: true, ServerDown: true, StartOffered: true } =>
            SessionConnectionPresentation.LocalServerStopped(_localServer.StartCommand),
        RemoteSessionAccess.Offline when _connectionFailed => SessionConnectionPresentation.Failed(RetryConnectionCommand),
        RemoteSessionAccess.Connecting or RemoteSessionAccess.Offline => SessionConnectionPresentation.Reconnecting(),
        _ => null,
    };

    public RemoteSessionAccess Access {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            if (value == RemoteSessionAccess.Denied) {
                Chat?.InvalidateReadingPosition(_sessionIds.Value);
                if (Subagent?.Chat is { ReadingFeedKey: { } subagentFeed } child)
                    child.InvalidateReadingPosition(subagentFeed);
            }
            this.RaisePropertyChanged(nameof(AccessNote));
            RaiseTabProjections();
        }
    } = RemoteSessionAccess.NoSession;

    /// The tabs' content lives while the lease's last verdict stands; an ended session keeps its
    /// transcript, and so does a dropped lane — the access banner has its own row above the panes,
    /// so it reads over the retained rows. A refusal is different: Denied, a session that has not
    /// started and an agent that moved to this machine show the note instead of a pane.
    /// The chat and the terminal are the exceptions. Before a session the chat shows under the note,
    /// empty, and offers the terminal; whether the terminal may show is the server's answer to its own
    /// subscribe, which it gives before a session too, so its pane shows whenever its tab is selected.
    public bool ShowsPanes =>
        (Access is RemoteSessionAccess.Ready or RemoteSessionAccess.Offline
            || Access == RemoteSessionAccess.Connecting && _hasEstablishedAccess) && !OriginChangedToLocal;

    // Loading and transport loss do not revoke context. A refusal still hides server data.
    public bool ShowsWorkContext => !_workAccessDenied && Access != RemoteSessionAccess.Denied && !OriginChangedToLocal;
    public bool HasAccessNotice => AccessNote.Length > 0;

    public bool ShowsChatPane =>
        (ShowsPanes || Access == RemoteSessionAccess.NoSession && !_hadSession && !OriginChangedToLocal) && IsChatActive && Subagent is null
        && LinkedSession is null;
    public bool ShowsSubagentPane => ShowsPanes && IsChatActive && Subagent is not null;
    public bool ShowsLinkedSession => ShowsPanes && IsChatActive && LinkedSession is not null;

    /// Whether the header offers the progressive disclosure toggle: the chat on screen, the session's,
    /// an open subagent's or a linked session's, has a graded reply.
    public bool ShowsProgressiveDisclosure => _showsProgressiveDisclosure.Value;
    readonly ObservableAsPropertyHelper<bool> _showsProgressiveDisclosure;

    /// A subagent's own transcript, shown in place of the chat until the user goes back.
    public SubagentPaneViewModel? Subagent {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowsChatPane));
            this.RaisePropertyChanged(nameof(ShowsSubagentPane));
        }
    }
    /// A participant's own session, shown read-only in place of the chat until the user goes back.
    public LinkedSessionPaneViewModel? LinkedSession {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowsChatPane));
            this.RaisePropertyChanged(nameof(ShowsLinkedSession));
        }
    }
    public bool ShowsTerminalPane => IsTerminalActive && !OriginChangedToLocal;
    public bool ShowsPullRequestPane => ShowsPanes && IsPullRequestActive;
    public bool ShowsArtefactsPane => ShowsPanes && IsArtefactsActive;

    // What the terminal reports its viewport on. Same reason as _sessionEndedChanges above for a
    // subject rather than this.WhenAnyValue; never disposed, so a projection raised after teardown
    // cannot throw.
    readonly BehaviorSubject<bool> _terminalPaneShown = new(false);

    void RaiseConnectionNotice() {
        this.RaisePropertyChanged(nameof(ConnectionNotice));
        this.RaisePropertyChanged(nameof(HasConnectionNotice));
        if (Chat is not null) Chat.WorkspaceNotice = ConnectionNotice;
        if (WorkContext is not null) WorkContext.HasWorkspaceNotice = HasConnectionNotice;
    }

    void RaiseTabProjections() {
        RaiseConnectionNotice();
        this.RaisePropertyChanged(nameof(ShowsWorkContext));
        this.RaisePropertyChanged(nameof(HasAccessNotice));
        this.RaisePropertyChanged(nameof(IsChatActive));
        this.RaisePropertyChanged(nameof(IsTerminalActive));
        this.RaisePropertyChanged(nameof(IsArtefactsActive));
        this.RaisePropertyChanged(nameof(IsPullRequestActive));
        this.RaisePropertyChanged(nameof(ShowsPullRequestTab));
        this.RaisePropertyChanged(nameof(ShowsSurfaceSwitch));
        this.RaisePropertyChanged(nameof(ShowsPullRequestPane));
        this.RaisePropertyChanged(nameof(ShowsArtefactsPane));
        this.RaisePropertyChanged(nameof(ShowsPanes));
        this.RaisePropertyChanged(nameof(ShowsChatPane));
        this.RaisePropertyChanged(nameof(ShowsSubagentPane));
        this.RaisePropertyChanged(nameof(ShowsLinkedSession));
        this.RaisePropertyChanged(nameof(ShowsTerminalPane));
        _terminalPaneShown.OnNext(ShowsTerminalPane);
    }

    public string AccessNote => OriginChangedToLocal ? OriginChangedNote : Access switch {
        RemoteSessionAccess.Connecting => "Connecting to the session…",
        RemoteSessionAccess.Denied => "You no longer have access to this session",
        RemoteSessionAccess.Offline => "Not connected to the server",
        RemoteSessionAccess.NoSession => !SessionEnded ? "Waiting for the session to start"
            : _hadSession ? ""
            : "The agent ended before its session started",
        _ => "",
    };

    /// Still on the launch's stand-in row: the registry has not listed the agent yet.
    public bool IsPlaceholder => _row.IsPlaceholder;

    readonly LocalMachine? _localMachine;

    /// Whether the listing recorded this session on this machine. False without the app's own machine id.
    public bool RecordedOnThisMachine => _row.RecordedOn(_localMachine?.Id);

    public RemoteSessionViewModel(
            AgentRow row, IAgentDirectory directory, SessionAccessService access, IPermissionService permissions,
            AgentActionService actions, IServerLane lane, SessionEventsReader readEvents, IUrlOpener opener, TimeProvider time, IWorkContextSource workContext,
            Func<ITerminalSurface>? surfaceFactory = null, IPlanArtifactSource? planArtifacts = null,
            SessionRunActivity? commands = null, IPullRequestSource? pullRequests = null,
            Action? requestSignIn = null, Action? linkGitHub = null, IObservable<Unit>? signInCompleted = null, IPlanSource? plans = null,
            ComposerDrafts? drafts = null, ChatFindMemory? finds = null, Func<string, Action>? inputSending = null,
            LastReads<PullRequestSnapshot>? pullRequestSnapshots = null, Action<string>? pullRequestLinksChanged = null,
            SubagentEventsReader? readSubagent = null, AccountReadings? readings = null, IMessageSenderSource? senders = null,
            IRemoteAgentsService? remoteAgents = null, IAppNotifier? notifier = null, IObservable<string?>? appSubject = null,
            IServerSessionsService? serverSessions = null, WorkContextLayout? workContextLayout = null,
            Func<AgentRow, HandoffComposerViewModel>? handoff = null, LocalMachine? localMachine = null,
            HandoffOutcomeReader? handoffOutcomes = null, IHeldMessagesApi? heldMessages = null,
            IPageContentSource? pageContent = null, PageLinkRouter? pageLinks = null, IWebViewAvailability? webView = null,
            Func<bool>? inAppPages = null, Func<Task>? retryConnection = null, LocalServerRecoveryViewModel? localServer = null,
            IAttachmentUploader? uploader = null, RemoteTranscriptCache? transcripts = null,
            IObservable<SessionModelCatalog>? models = null, PendingWakeUps? wakeUps = null, ChatMarks? chatMarks = null,
            PromptImageFiles? promptImages = null, ChatReadingPositions? readingPositions = null, DesktopUsage? usage = null,
            GroupChatServices? groupChat = null) {
        _usage = usage ?? DesktopUsage.Off;
        _drafts = drafts;
        _localMachine = localMachine;
        _handoffFactory = handoff;
        _time = time;
        RetryConnectionCommand = ReactiveCommand.CreateFromTask(async () => {
            if (retryConnection is not null) await retryConnection();
            else if (SessionId is { } sessionId) AcquireLease(sessionId);
        });
        _disposables.Add(RetryConnectionCommand);
        _localServer = localServer;
        if (localServer is not null)
            localServer.WhenAnyValue(x => x.ServerDown, x => x.IsStarting, x => x.StartOffered)
                .ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(_ => RaiseConnectionNotice()).DisposeWith(_disposables);
        _permissions = permissions;
        _transcripts = transcripts;
        _readSubagent = readSubagent;
        _lane = lane;
        _readEvents = readEvents;
        _row = row;
        _rows = new BehaviorSubject<AgentRow>(row);
        _titles = new BehaviorSubject<string>(row.Title ?? row.Vendor);
        _opener = opener;
        _access = access;
        AgentId = row.Id;
        _sessionIds = new BehaviorSubject<string?>(row.SessionId);
        _session = new BehaviorSubject<ChatSessionInfo>(SessionInfo(row, ended: row.IsEndedSession));

        var planActivity = new PlanActivity();
        Artefacts = new ArtefactsTabViewModel(planArtifacts, planActivity, time, opener: opener,
            pageContent: pageContent, pageLinks: pageLinks, webView: webView, inAppPages: inAppPages);
        Artefacts.OpenRequested += ShowArtefacts;
        Artefacts.WhenAnyValue(a => a.HasAny, a => a.IsLoading, (has, loading) => has || (loading && ShowsArtefactsTab))
            .Subscribe(show => {
                ShowsArtefactsTab = show;
                if (!show && IsArtefactsActive) ActiveTab = RemoteTab.Chat;
            }).DisposeWith(_disposables);
        var runs = _runs = new SessionRuns(time) { OpensSubagents = readSubagent is not null };
        commands?.Track(row.Key, runs).DisposeWith(_disposables);
        WorkContext = new WorkContextViewModel(_presence, workContext, time, opener, runs,
            requestSignIn, signInCompleted, actions.OpenWorkItemInWeb, plans, planActivity,
            artefacts: Artefacts, isRemote: true, serverLane: lane.Status,
            canSendToAgent: () => Chat is { ShowsComposer: true, CanSendText: true },
            sendToAgent: text => Chat?.SendTextAsync(text) ?? Task.FromResult(false),
            canDraftForAgent: CanPrefillComposer, draftForAgent: PrefillComposer, models: models, modelHost: ModelHost.Of(row),
            layout: workContextLayout);
        WorkContext.RunOpened += OpenSubagent;
        _disposables.Add(Disposable.Create(() => WorkContext.RunOpened -= OpenSubagent));
        WorkContext.LinkedSessionOpened += OpenLinkedSession;
        _disposables.Add(Disposable.Create(() => WorkContext.LinkedSessionOpened -= OpenLinkedSession));
        // An open subagent or linked session belongs to the session it was opened from.
        _sessionIds.DistinctUntilChanged().Skip(1)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(_ => {
                CloseSubagent();
                CloseLinkedSession();
            }).DisposeWith(_disposables);
        PullRequests = pullRequests is null ? null : new PullRequestContextViewModel(
            _presence.Select(dto => dto is null ? null : dto with { RepoPath = null, WorktreePath = null, BorrowedFrom = null }),
            pullRequests, time, opener, () => ActiveTab = RemoteTab.PullRequest,
            requestSignIn, linkGitHub, signInCompleted, () => WorkContext.PrimaryRepository, snapshots: pullRequestSnapshots,
            linksChanged: pullRequestLinksChanged, requestFix: PrefillComposer, canRequestFix: CanPrefillComposer);
        if (PullRequests is { } context)
            context.HasPullRequestChanges.CombineLatest(context.WhenAnyValueUnsafe(pr => pr.HasListed), (has, listed) => (has, listed))
                .Subscribe(state => {
                    ShowsPullRequestTab = state.has;
                    if (!state.has && IsPullRequestActive && state.listed) ActiveTab = RemoteTab.Chat;
                }).DisposeWith(_disposables);
        lane.Status.Select(s => s.State).DistinctUntilChanged().Skip(1)
            .Where(state => state == ServerLaneState.Connected).ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(_ => { PullRequests?.ServerReconnected(); _held?.Refresh(); }).DisposeWith(_disposables);

        WorkContext.PullRequests = PullRequests;
        _accessStates.Where(s => s == SessionAccessState.Established)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(_ => {
                // A session's first grant finds the read the session switch started.
                if (_leasedSession is not { } session) return;
                if (session == _artefactsGrantSession) Artefacts.Refresh();
                else Artefacts.RefreshUnlessReady();
                _artefactsGrantSession = session;
            }).DisposeWith(_disposables);
        var viewer = _rows.Select(r => AgentViewerAccess.From(r.ViewerRights) with { AtTerminal = r.IsAttached }).DistinctUntilChanged();
        // An attached agent has no terminal here: its session runs wherever its owner started it.
        var hasTerminal = !row.IsAttached && HostedHarnessCatalog.ShowsTerminal(null, row.Vendor);
        ChatInput input = row.Origin == AgentOrigin.Server
            ? new ReadOnlyChatInput()
            : new ServerChatInput(row.Id, lane, _accessStates, _session, hasTerminal,
                WorkContext.WhenAnyValue(context => context.ViewerIdentity), viewer,
                uploader is null || remoteAgents is null ? null
                    : _rows.CombineLatest(remoteAgents.Daemons, appSubject ?? SignedInSubject.From(lane.Status), AcceptsAttachments)
                        .DistinctUntilChanged());
        viewer.Subscribe(access => StopRefusal = access.CanPressKeys ? null : access.ControlRefusal).DisposeWith(_disposables);
        _held = heldMessages is null || row.Origin == AgentOrigin.Server
            ? null
            : new HeldMessagesViewModel(row.Id, heldMessages, lane.HeldMessagesChanged, HeldViewer(lane.Status, _rows));
        Func<string, IChatTranscriptFeed> ownFeeds = key => new RemoteTranscriptFeed(key, row.Vendor, _accessStates, readEvents, lane, time, Log, cache: transcripts,
            canCopySession: () => CanCopyTranscript(key));
        GroupChatSession? group = null;
        GroupChatSeam? seam = null;
        GroupParticipantsViewModel? participants = null;
        if (groupChat is not null) {
            group = new GroupChatSession(_rows, groupChat.Client, groupChat.Lane, groupChat.Availability, time, Log, groupChat.Held)
                .DisposeWith(_disposables);
            seam = new GroupChatSeam(group, groupChat.Directory);
            var members = participants = new GroupParticipantsViewModel(group, groupChat.Client, HostedHarnessCatalog.LabelFor).DisposeWith(_disposables);
            WorkContext.Participants = members;
            ownFeeds = seam.Feeds(ownFeeds, id => groupChat.OpenSession(id, members.VendorOf(id) ?? _row.Vendor, time, Log),
                HostedHarnessCatalog.LabelFor, time, Log)!;
            // A listed group reads as one in a session-only chat too, which still sends nothing.
            if (row.Origin != AgentOrigin.Server) input = new GroupChatInput(input, group, groupChat.Client, HostedHarnessCatalog.LabelFor);
        }
        var turns = group is null || groupChat is null ? null
            : new GroupTurnsViewModel(group, groupChat.Client, HostedHarnessCatalog.LabelFor, text => Chat?.Draft(text), seam).DisposeWith(_disposables);
        Chat = new ChatTabViewModel(
            row.Id, AgentOrigin.Remote, seam?.Session(_session) ?? _session, Observable.Return<string[]?>(null), input,
            uploader ?? new NoAttachmentUploader(), ownFeeds,
            // A session-only chat has no agent here to answer for it: no session, no cards, no send.
            opener, time, permissions, runs, missingNote: MissingNote,
            sessionId: IsSessionOnly ? Observable.Return<string?>(null) : seam?.SessionIds(_sessionIds) ?? _sessionIds,
            localDaemonOnAppServer: directory.LocalDaemonOnAppServer,
            serverQueue: Observable.Switch(_sessionIds
                .Select(sid => sid is null
                    ? Observable.Empty<IReadOnlyList<QueuedInputItem>>()
                    : lane.PendingInputChanged.Where(u => u.SessionId == sid).Select(u => u.Items))),
            planActivity: planActivity, openCard: OpenCard, drafts: drafts, models: models, chatMarks: chatMarks, senders: senders, promptImages: promptImages, readingPositions: readingPositions,
            accountReadings: row.MachineBadge is { } daemon ? readings?.Remote(daemon) : null, usageClock: readings?.Clock,
            signInCompleted: signInCompleted,
            handoffOutcome: handoffOutcomes is null ? null : Observable.Switch(_sessionIds.DistinctUntilChanged()
                .Select(sid => HandoffOutcomeReader.CardFor(handoffOutcomes, sid))),
            openLink: Artefacts.OpenLink, viewerAccess: viewer, heldMessages: _held, findMemory: finds, wakeUps: wakeUps, usage: _usage,
            cardAgentIds: seam?.CardAgentIds(row.Id)) {
            InputSending = inputSending,
            Reclaimer = HeapReclaimer.Shared,
            ContinueWith = group is null || groupChat is null || IsSessionOnly ? null : ContinueWithFor(group, groupChat).DisposeWith(_disposables),
            GroupTurns = turns,
            CrewBar = turns is null || group is null || groupChat is null || participants is null ? null
                : new GroupCrewBarViewModel(group, groupChat.Client, HostedHarnessCatalog.LabelFor, participants, turns, null,
                    handle => Chat?.Address(handle), time, GroupCrewBarViewModel.EverySecond()).DisposeWith(_disposables),
        };
        WorkContext.Topics = Chat.Topics;
        WorkContext.Bookmarks = Chat.Bookmarks;
        Chat.Topics.Revealing += ShowTopic;
        _disposables.Add(Disposable.Create(() => Chat.Topics.Revealing -= ShowTopic));
        this.WhenAnyValue(vm => vm.AccessNote).Subscribe(_ => RaiseConnectionNotice()).DisposeWith(_disposables);
        lane.Status.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(status => {
            _connectionFailed = status is { State: ServerLaneState.Retrying, Failure: not null };
            RaiseConnectionNotice();
        }).DisposeWith(_disposables);
        _showsProgressiveDisclosure = Observable.Switch(this.WhenAnyValue(vm => vm.IsChatActive, vm => vm.Chat, vm => vm.Subagent, vm => vm.LinkedSession,
                (active, chat, subagent, linked) => active ? linked?.Chat ?? subagent?.Chat ?? chat : null)
            .Select(static chat => chat is null ? Observable.Return(false) : chat.WhenAnyValue(c => c.HasProgressiveDisclosureMarks)))
            .ToProperty(this, vm => vm.ShowsProgressiveDisclosure)
            .DisposeWith(_disposables);
        Chat.Tasks.RunOpened += OpenSubagent;
        _disposables.Add(Disposable.Create(() => Chat.Tasks.RunOpened -= OpenSubagent));
        lane.Status.Select(s => s.Subject).DistinctUntilChanged()
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(subject => {
                _viewerSubject = subject;
                PublishSession(SessionEnded);
            }).DisposeWith(_disposables);
        if (PullRequests is { } fixHost)
            Chat.WhenAnyValue(chat => chat.ShowsComposer).Subscribe(_ => fixHost.FixAvailabilityChanged()).DisposeWith(_disposables);
        Chat.WhenAnyValue(chat => chat.ShowsComposer, chat => chat.CanSendText, (_, _) => Unit.Default)
            .Subscribe(_ => WorkContext.AgentInputAvailabilityChanged()).DisposeWith(_disposables);
        Terminal = surfaceFactory is not null && row.Origin != AgentOrigin.Server && hasTerminal
            ? new RemoteTerminalViewModel(row.Id, lane, _accessStates, _sessionEndedChanges, _terminalPaneShown, time, surfaceFactory,
                _rows.Select(r => r.TerminalInput), viewer)
            : null;
        if (Terminal is not null) Chat.ShowTerminal = () => ActiveTab = RemoteTab.Terminal;
        Apply(row);

        // The server re-checks ownership on every write; this only avoids offering a rename that
        // would be refused. A listed session is the server's own record, so it stays renamable
        // after it ends; the listing folds the owner through the account's aliases.
        var canRename = remoteAgents is null
            ? Observable.Return(false)
            : _rows.CombineLatest(_sessionEndedChanges, _originChangedChanges, appSubject ?? SignedInSubject.From(lane.Status),
                (r, ended, movedLocal, viewer) => (!ended || r.Origin == AgentOrigin.Server) && !movedLocal
                    && r.SessionId is { Length: > 0 } && viewer is not null
                    && (r.OwnerUserId == viewer || (r is { Origin: AgentOrigin.Server, OwnerIsViewer: true })))
                .ObserveOn(RxSchedulers.MainThreadScheduler);
        TitleEditor = new SessionTitleEditorViewModel(_titles, canRename, async (title, ct) => {
                if (remoteAgents is null || _row.SessionId is not { Length: > 0 } sessionId)
                    return new SessionRenameResult(false, null, SessionRenameReasons.NotFound);
                var result = await remoteAgents.RenameAsync(row.Id, sessionId, title, ct);
                if (result.Applied) serverSessions?.ApplyRename(sessionId, result.Title is { Length: > 0 } shown ? shown : title);
                return result;
            },
            notifier ?? new AppNotifier());
        _disposables.Add(TitleEditor);

        if (handoff is not null)
            // Only the fields the composer reads reach the UI thread; every other revision stays here.
            directory.Rows.Connect()
                .Filter(r => r.Key == row.Key)
                .SelectMany(changes => changes.Where(c => c.Reason != ChangeReason.Remove).Select(c => c.Current))
                .Where(r => r.IsEndedSession)
                .DistinctUntilChanged(r => (r.RepoGroupKey, r.Branch, r.RepoPath, r.WorktreePath, r.Vendor, r.Title, r.Recording))
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(r => _handoff?.UpdateSource(HandoffComposerViewModel.SourceOf(r)))
                .DisposeWith(_disposables);

        directory.Rows.Connect()
            .Filter(r => r.Key == row.Key)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(changes => {
                foreach (var change in changes) {
                    // A server row leaving the loaded set is a page cut or a scope change, not the
                    // session ending: the workspace stays bound to the session it holds.
                    if (change.Reason == ChangeReason.Remove && IsSessionOnly) continue;
                    if (change.Reason == ChangeReason.Remove) {
                        // The local daemon took the agent over: the row ended, the session did not.
                        // A shared agent id is not evidence of that on its own — the dedup fails
                        // open, so two unrelated agents can carry one id. The proof is the
                        // directory's: this agent runs on the daemon it proved is the local one's
                        // twin, and both rows carry the same session id. The directory publishes
                        // the local add and this removal in one edit, so that row is already in the
                        // cache here; a later one would read as an ended session.
                        // Never once a terminal status has ended this session: that verdict came
                        // from the authority that was winning, and the local row reappearing behind
                        // the retired remote one is retained history rather than a takeover.
                        if (!SessionEnded
                            && directory.IsProvenLocalTwin(row.Id)
                            && directory.Rows.Lookup($"local:{row.Id}") is { HasValue: true, Value: { SessionId.Length: > 0 } twin }
                            && twin.SessionId == _row.SessionId) {
                            OriginChangedToLocal = true;
                            // Nothing is answerable through a released lease, and the agent is not
                            // this host's to stop any more.
                            Access = RemoteSessionAccess.NoSession;
                        } else {
                            SessionEnded = true;
                            PublishSession(ended: true);
                            if (_stopAccepted) _ended.OnNext(Unit.Default);
                        }
                        Release();
                        continue;
                    }
                    Apply(change.Current);
                }
            })
            .DisposeWith(_disposables);

        OpenInWebCommand = ReactiveCommand.Create(() => {
            if (IsSessionOnly) actions.OpenSessionInWeb(row.Id);
            else actions.OpenInWebRemote(row.Id);
        });
        var stopKey = AgentActionService.StopKey(AgentOrigin.Remote, row.Id);
        var canStop = _sessionEndedChanges
            .CombineLatest(_originChangedChanges, actions.StopsInFlight, viewer, _rows.Select(r => r.Status == AgentRow.DaemonDownStatus),
                (ended, movedLocal, inFlight, access, daemonDown) => !IsSessionOnly && !ended && !movedLocal && !inFlight.Contains(stopKey)
                    && access.CanPressKeys && !daemonDown);
        StopCommand = ReactiveCommand.Create(
            () => actions.RequestStop(row.Id, $"{_row.Vendor} · {_row.RepoGroupLabel}", _row.Kind, AgentOrigin.Remote,
                accepted: () => RxSchedulers.MainThreadScheduler.Schedule(() => {
                    _stopAccepted = true;
                    if (SessionEnded) _ended.OnNext(Unit.Default);
                })),
            canStop);
        ShowPullRequestCommand = ReactiveCommand.Create(() => { if (ShowsPullRequestTab) Choose(RemoteTab.PullRequest); });
        _disposables.Add(ShowPullRequestCommand);
        ShowChatCommand = ReactiveCommand.Create(() => Choose(RemoteTab.Chat));
        ShowTerminalCommand = ReactiveCommand.Create(() => { if (ShowsTerminalTab) Choose(RemoteTab.Terminal); });
        _disposables.Add(OpenInWebCommand);
        _disposables.Add(StopCommand);
        _disposables.Add(ShowChatCommand);
        _disposables.Add(ShowTerminalCommand);
        ShowArtefactsCommand = ReactiveCommand.Create(() => { if (ShowsArtefactsTab) Choose(RemoteTab.Artefacts); });
        _disposables.Add(ShowArtefactsCommand);
        _disposables.Add(_lease);
        RaiseConnectionNotice();
    }

    /// <summary>The rights the held list reads under. A remote row outlives sign-outs and profile switches, and its
    /// rights were read for whoever was connected when it arrived, so a row counts only while the lane is connected as
    /// the account it arrived under; any other time the list has no rights and empties, and an earlier owner's list,
    /// with its Approve and Reject, never reaches the next person. Status is subscribed first, so the row this session
    /// opens with is stamped with the account the lane is connected as right then.</summary>
    static IObservable<AgentViewerAccess> HeldViewer(IObservable<ServerLaneStatus> status, IObservable<AgentRow> rows) =>
        Observable.Merge(status.Select(s => (Row: (AgentRow?)null, Status: (ServerLaneStatus?)s)),
                rows.Select(row => (Row: (AgentRow?)row, Status: (ServerLaneStatus?)null)))
            .Scan(new HeldRights(null, null, null), (held, e) => e.Row is { } row
                ? held with { Row = row, RowAccount = held.Account }
                : held with { Account = e.Status!.State == ServerLaneState.Connected ? e.Status.Subject ?? "" : null })
            .Where(held => held.Row is not null)
            .Select(held => held.Account is not null && held.RowAccount == held.Account
                ? AgentViewerAccess.From(held.Row!.ViewerRights)
                : AgentViewerAccess.Unrestricted);

    /// <summary>The newest row, the account the lane was connected as when it arrived, and the account it is connected as
    /// now; null when it was not or is not connected.</summary>
    sealed record HeldRights(AgentRow? Row, string? RowAccount, string? Account);

    void Apply(AgentRow row) {
        _row = row;
        PublishWorkPresence();
        var sessionId = row.SessionId;
        if (!_hadSession && sessionId is not null) {
            _hadSession = true;
            this.RaisePropertyChanged(nameof(AccessNote));
            this.RaisePropertyChanged(nameof(ShowsChatPane));
        }
        if (_sessionIds.Value != sessionId) _sessionIds.OnNext(sessionId);
        Title = row.Title ?? row.Vendor;
        _titles.OnNext(Title);
        _rows.OnNext(row);
        RepoLabelText = row.Origin == AgentOrigin.Server
            ? row.OwnerName is { Length: > 0 } owner ? $"{row.RepoGroupLabel} · {owner}" : row.RepoGroupLabel
            : row.IsAttached ? AttachedAgentCopy.SteeredSession
            : $"{row.RepoGroupLabel} · on {row.MachineBadge}";
        if (row.Origin == AgentOrigin.Server) {
            // The lease follows the session: acquired whatever its status, never released on an end,
            // and the end itself is the server's word on the row, not an agent's verdict.
            SessionEnded = row.IsEndedSession;
            _seenLive |= !SessionEnded;
            SyncHandoff();
            if (sessionId is { Length: > 0 } && sessionId != _leasedSession) AcquireLease(sessionId);
            PublishSession(ended: SessionEnded);
            this.RaisePropertyChanged(nameof(IsSessionOnly));
            this.RaisePropertyChanged(nameof(ShowsStop));
            return;
        }
        if (SessionStatusDots.IsTerminal(row.Status)) {
            SessionEnded = true;
            PublishSession(ended: true);
            if (_seenLive) _ended.OnNext(Unit.Default);
            Release();
            return;
        }
        // The row can come back: a transient empty registry snapshot removes it and the refresh
        // that follows re-adds the same live session, which must not stay hidden behind the
        // removal's verdict. Release() cleared the leased id, so the lease is re-acquired below.
        SessionEnded = false;
        OriginChangedToLocal = false;
        _seenLive = true;

        if (sessionId != _leasedSession) {
            Release();
            if (sessionId is null) Access = RemoteSessionAccess.NoSession;
            else AcquireLease(sessionId);
        }
        // After the lease moved: a new session id rebuilds the chat's feed, and one constructed
        // while the previous lease's Established still stood would seed and tail under a lease this
        // row no longer holds.
        PublishSession(ended: false);
    }

    void PublishWorkPresence() {
        var sessionId = _workAccessDenied ? null : _row.SessionId;
        _presence.OnNext(new AgentStatusDto(_row.Id, _row.Kind, _row.Vendor, _workAccessDenied ? null : _row.RepoPath, _row.Status,
            null, null, null, _row.CreatedAt, _row.Model, _row.RequesterDisplay,
            Title: _row.Title, WorktreePath: _workAccessDenied ? null : _row.WorktreePath,
            WorkLocation: _workAccessDenied ? null : _row.WorkLocation,
            BorrowedFrom: _workAccessDenied ? null : _row.BorrowedFrom, SessionId: sessionId,
            Branch: _workAccessDenied ? null : _row.Branch, AwaitingInput: _row.AwaitingInput, AccountId: _row.AccountId));
        if (string.IsNullOrEmpty(sessionId)) PullRequests?.ClearSession();
    }

    /// Reopening a refused session asks the server again; a genuine revocation answers Denied again.
    public void RecheckAccess() {
        if (Access == RemoteSessionAccess.Denied && _leasedSession is { } sessionId) _access.RecheckDenied(sessionId);
    }

    void AcquireLease(string sessionId) {
        if (_leasedSession != sessionId) _hasEstablishedAccess = false;
        _leasedSession = sessionId;
        // The lease's first state arrives asynchronously; without this the pane keeps the previous
        // session's verdict until it does.
        Access = RemoteSessionAccess.Connecting;
        var lease = _access.Acquire(sessionId);
        var states = lease.State.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(s => {
            _accessStates.OnNext(s);
            if (s == SessionAccessState.Denied) {
                _hasEstablishedAccess = false;
                _workAccessDenied = true;
                PublishWorkPresence();
            } else if (s == SessionAccessState.Established && _workAccessDenied) {
                _workAccessDenied = false;
                PublishWorkPresence();
            }
            if (s == SessionAccessState.Established) _hasEstablishedAccess = true;
            Access = s switch {
                SessionAccessState.Established => RemoteSessionAccess.Ready,
                SessionAccessState.Denied => RemoteSessionAccess.Denied,
                SessionAccessState.Unavailable => RemoteSessionAccess.Offline,
                _ => RemoteSessionAccess.Connecting,
            };
        });
        _lease.Disposable = new CompositeDisposable(states, lease);
    }

    /// An unchanged row republishes nothing, so the pane's session handling runs only on a change.
    void PublishSession(bool ended) {
        var info = SessionInfo(_row, ended) with {
            // The directory folds the owner through the account's aliases where the listing names
            // the session; the raw subject compare covers a registry row the listing has not.
            IsOwnedByCurrentUser = _row.OwnerIsViewer ?? (!string.IsNullOrWhiteSpace(_viewerSubject)
                && string.Equals(_row.OwnerUserId, _viewerSubject, StringComparison.Ordinal)),
        };
        if (info != _session.Value) _session.OnNext(info);
    }

    /// Pinned to the daemon the row runs on, as the listing names it for the row's owner.
    ContinueWithViewModel ContinueWithFor(GroupChatSession group, GroupChatServices groupChat) {
        var pinned = _rows.CombineLatest(groupChat.RemoteAgents.Daemons,
                (r, daemons) => daemons.FirstOrDefault(d => d.Name == r.MachineBadge && d.OwnerUserId == r.OwnerUserId))
            .Replay(1).RefCount();
        return new ContinueWithViewModel(AgentId, group, groupChat.Client,
            pinned.Select(d => d?.SupportedVendors), pinned.Select(d => d?.Capabilities), _rows.Select(r => r.MachineBadge ?? ""),
            groupChat.ModelCatalog, () => Chat.ComposerText, () => Chat.ComposerText = "");
    }

    /// Only a session hosted by one of the signed-in account's daemons, which fetches the files with its
    /// owner's credential. The daemon listing is that proof: the server folds it through the account's
    /// aliases and the service empties it on an account switch, so a daemon kept under a merged older id
    /// still qualifies. An attached session submits text alone, and a review participant's daemon
    /// refuses files. A missing launch kind stays attachable: an older server does not send one.
    internal static bool AcceptsAttachments(AgentRow row, IReadOnlyList<DaemonInfo> daemons, string? viewer) =>
        !row.IsAttached && row.LaunchKind is null or "Default"
        && viewer is { Length: > 0 } && row is { OwnerUserId: { Length: > 0 } owner, MachineBadge: { } name }
        && daemons.FirstOrDefault(d => d.Name == name && d.OwnerUserId == owner) is { } daemon
        && LaunchAttachments.IsCapable(daemon.Version);

    /// A session-only row's chat is never messageable: the notice says why, ended, parked or in a
    /// terminal, unless the ended session's hand-off composer stands in its place.
    ChatSessionInfo SessionInfo(AgentRow row, bool ended) =>
        ChatSessionInfo.FromRemote(row, ended,
            row.Origin != AgentOrigin.Server ? "" : ended ? _handoff is null ? EndedNote : ""
            : row.Status == AgentRow.ParkedStatus ? ParkedNote : TerminalNote);

    /// An ended session-only row offers a hand-off for as long as it stays ended.
    void SyncHandoff() {
        if (_handoffFactory is null) return;
        if (SessionEnded && _handoff is null) {
            _handoff = _handoffFactory(_row);
            Chat.Handoff = _handoff;
            _ = _handoff.InitializeAsync(CancellationToken.None);
        } else if (!SessionEnded && _handoff is not null) {
            DisposeHandoff();
        }
    }

    void DisposeHandoff() {
        if (_handoff is not { } handoff) return;
        _handoff = null;
        Chat.Handoff = null;
        handoff.Dispose();
    }

    void Release() {
        _leasedSession = null;
        _lease.Disposable = Disposable.Empty;
        _accessStates.OnNext(SessionAccessState.Unavailable);
    }

    bool CanCopyTranscript(string sessionId) =>
        _sessionIds.Value == sessionId && Access != RemoteSessionAccess.Denied;

    static void Log(string note) => Console.Error.WriteLine($"kcap: remote chat: {note}");

    public void HandDraftTo(AgentOrigin origin) {
        if (_drafts is null) return;
        // Taken before the move: the move tells this composer its draft is gone, and an emptied box no longer names
        // the send it showed, so the send's text would land in the moved draft twice.
        var (sends, inComposer) = Chat.TakeUnconfirmedSends();
        _drafts.Move(AgentOrigin.Remote, origin, AgentId);
        _drafts.Return(origin, AgentId, sends, inComposer);
    }

    /// The server keeps a subagent's events on a stream of its own, which only its events route serves.
    void OpenSubagent(RunRow row) {
        if (row.AgentId is not { } subagentId || _sessionIds.Value is not { } sessionId || _readSubagent is not { } read) return;
        var vendor = _row.Vendor;
        SubagentPaneViewModel? pane = null;
        // The chat opens its feed while the pane is still being built; until then the row it opened on answers.
        pane = new SubagentPaneViewModel(
            _runs, row, Title, AgentOrigin.Remote, AgentId, vendor, $"{sessionId}/{subagentId}",
            _ => new RemoteSubagentFeed(sessionId, subagentId, vendor, read, () => pane?.IsRunning ?? row.IsRunning, _time, Log,
                _accessStates, () => CanCopyTranscript(sessionId), _transcripts is { } cache ? () => cache.Stamp(sessionId).Generation : null),
            _opener, _time, _permissions, CloseSubagent, _usage, Chat?.ReadingPositions);
        CloseLinkedSession();
        ReplaceSubagent(pane);
        ActiveTab = RemoteTab.Chat;
    }

    void CloseSubagent() => ReplaceSubagent(null);

    void ShowTopic() {
        CloseSubagent();
        CloseLinkedSession();
        ActiveTab = RemoteTab.Chat;
    }

    void OpenLinkedSession(string sessionId, string title) {
        var vendor = WorkContext.Participants?.VendorOf(sessionId) ?? _row.Vendor;
        CloseSubagent();
        ReplaceLinkedSession(new LinkedSessionPaneViewModel(sessionId, title, vendor,
            id => GroupTranscriptFeed.OpenSession(id, vendor, _access, _readEvents, _lane, _time, Log),
            _opener, _time, _permissions, CloseLinkedSession));
        ActiveTab = RemoteTab.Chat;
    }

    void CloseLinkedSession() => ReplaceLinkedSession(null);

    void ReplaceLinkedSession(LinkedSessionPaneViewModel? next) {
        var previous = LinkedSession;
        LinkedSession = next;
        if (previous is not null) _ = previous.TeardownAsync();
    }

    void ReplaceSubagent(SubagentPaneViewModel? next) {
        var previous = Subagent;
        Subagent = next;
        if (previous is not null) _ = previous.TeardownAsync();
    }

    public async Task TeardownAsync() {
        _disposables.Dispose();
        DisposeHandoff();
        Artefacts.OpenRequested -= ShowArtefacts;
        await Chat.TeardownAsync();
        if (Subagent is { } subagent) await subagent.TeardownAsync();
        if (LinkedSession is { } linked) await linked.TeardownAsync();
        if (Terminal is { } terminal) await terminal.TeardownAsync();
        await WorkContext.TeardownAsync();
        await Artefacts.TeardownAsync();
        if (PullRequests is { } pullRequests) await pullRequests.TeardownAsync();
    }
}
