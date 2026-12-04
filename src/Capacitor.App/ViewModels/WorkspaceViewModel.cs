using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Capacitor.App.Services;
using Capacitor.Cli.Core.Harness;
using Capacitor.App.ViewModels.Composer;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.App.Services.Composer;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.PullRequests;
using Capacitor.Cli.Core.Resume;
using Capacitor.Telemetry.Catalog;
using Capacitor.Remote.Models;
using DynamicData;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

public enum WorkspaceTab { Chat, Terminal, PullRequest, Artefacts }

/// Owns the persistent Chat, Terminal and PR surfaces for one agent. Presence is
/// replayed as accumulated state so each subscriber receives an already-cached agent.
/// Ended or removed agents retain their last known session context.
public sealed class WorkspaceViewModel : ReactiveObject, ISessionWorkspace {
    const string UnresolvedKind = "unresolved";
    /// The attach's own word for no daemon answering on the socket, which Start daemon repairs.
    const string DaemonStoppedReason = "daemon_unreachable";

    public SessionConnectionPresentation? ConnectionNotice {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasConnectionNotice));
            this.RaisePropertyChanged(nameof(ShowsStartingNotice));
            RaiseConnectionPresentation();
            if (Chat is not null) Chat.WorkspaceNotice = ConnectionNotice;
            if (WorkContext is not null) WorkContext.HasWorkspaceNotice = HasConnectionNotice || IsStarting;
        }
    }
    public bool HasConnectionNotice => ConnectionNotice is not null;
    public bool ShowsStartingNotice => IsStarting && !HasConnectionNotice && !IsTerminalActive;
    public SessionConnectionPresentation StartingNotice => SessionConnectionPresentation.Starting(StartingText);
    public ReactiveCommand<Unit, Unit> RetryConnectionCommand { get; }
    public ReactiveCommand<Unit, Unit> StartDaemonCommand { get; }

    SessionConnectionPresentation? TerminalNotice =>
        TerminalNotices.For(Terminal.State, Terminal.ReattachCommand, Terminal.DetachCommand, Terminal.RetryResolveCommand);

    // Keep the terminal laid out behind the centered notice so the attach can use its measured size.
    // A session no restart resumed has no process, so its blank screen gives way to the notice too.
    public bool HasTerminalPaneNotice => IsTerminalActive && Terminal.State.Phase is
        TerminalSessionPhase.Resolving or TerminalSessionPhase.Connecting or TerminalSessionPhase.Resuming
        or TerminalSessionPhase.NotFound or TerminalSessionPhase.Failed or TerminalSessionPhase.Interrupted;
    public SessionConnectionPresentation? TerminalPaneNotice => HasTerminalPaneNotice ? ConnectionNotice ?? TerminalNotice : null;
    public bool ShowsTerminalSurface => IsTerminalActive && !HasTerminalPaneNotice;

    // The daemon's notice takes priority when it offers a recovery for the whole session.
    public SessionConnectionPresentation? BannerNotice =>
        ShowsChat || HasTerminalPaneNotice ? null : ConnectionNotice ?? (IsTerminalActive ? TerminalNotice : null);
    public bool HasBannerNotice => BannerNotice is not null;

    void RaiseBannerNotice() {
        this.RaisePropertyChanged(nameof(BannerNotice));
        this.RaisePropertyChanged(nameof(HasBannerNotice));
    }

    void RaiseConnectionPresentation() {
        RaiseBannerNotice();
        this.RaisePropertyChanged(nameof(TerminalPaneNotice));
        this.RaisePropertyChanged(nameof(HasTerminalPaneNotice));
        this.RaisePropertyChanged(nameof(ShowsTerminalSurface));
    }

    public string AgentId { get; }

    readonly ObservableAsPropertyHelper<string> _title;
    public string Title => _title.Value;

    public SessionTitleEditorViewModel TitleEditor { get; }

    readonly ObservableAsPropertyHelper<string> _repoLabelText;
    /// Checkout under the title (`repo / worktree`); harness/transport live in the work-context pane.
    public string RepoLabelText => _repoLabelText.Value;

    readonly ObservableAsPropertyHelper<bool> _showsTerminalTab;
    public bool ShowsTerminalTab => _showsTerminalTab.Value;

    readonly ObservableAsPropertyHelper<bool> _sessionEnded;
    public bool SessionEnded => _sessionEnded.Value;

    readonly ObservableAsPropertyHelper<string?> _sessionId;
    /// The session the daemon reports for this agent, which a finished agent's workspace hands off by.
    public string? SessionId => _sessionId.Value;

    readonly ObservableAsPropertyHelper<string?> _lastStatus;
    /// The daemon's latest status word for this agent; Completed and Failed end differently.
    public string? LastStatus => _lastStatus.Value;

    readonly ObservableAsPropertyHelper<bool> _isStarting;
    /// A launch the daemon has not published yet; the header and the starting panel read the
    /// directory's pending row until the first dto lands.
    public bool IsStarting => _isStarting.Value;

    readonly ObservableAsPropertyHelper<bool> _hasAgent;
    /// The header's actions address an agent the daemon reports: before that the web page does not exist.
    public bool HasAgent => _hasAgent.Value;

    readonly ObservableAsPropertyHelper<bool> _showsStop;
    /// Stop reaches a starting launch too: the daemon cancels it before its agent registers.
    public bool ShowsStop => _showsStop.Value;

    readonly ObservableAsPropertyHelper<string> _startingText;
    public string StartingText => _startingText.Value;

    public TerminalTabViewModel Terminal { get; }

    public IObservable<Unit> Ended { get; }

    /// Built once, on the first dto; the reader comes from transcript_format and the input channel
    /// from has_terminal.
    /// Whether the header offers the progressive disclosure toggle: the chat on screen, the session's,
    /// an open subagent's or a linked session's, has a graded reply.
    public bool ShowsProgressiveDisclosure => _showsProgressiveDisclosure.Value;
    readonly ObservableAsPropertyHelper<bool> _showsProgressiveDisclosure;

    /// A subagent's own transcript, shown in place of the chat until the user goes back.
    public SubagentPaneViewModel? Subagent {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowsChat));
            this.RaisePropertyChanged(nameof(ShowsSubagent));
            RaiseBannerNotice();
        }
    }

    /// A participant's own session, shown read-only in place of the chat until the user goes back.
    public LinkedSessionPaneViewModel? LinkedSession {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowsChat));
            this.RaisePropertyChanged(nameof(ShowsLinkedSession));
            RaiseBannerNotice();
        }
    }

    public ChatTabViewModel? Chat {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowsChat));
            RaiseBannerNotice();
        }
    }

    /// The right pane. Fed by the same presence stream as the header, so the daemon cache has one
    /// subscription per workspace, not two.
    public WorkContextViewModel WorkContext { get; }
    public PullRequestContextViewModel? PullRequests { get; }
    public ArtefactsTabViewModel Artefacts { get; }
    public bool ShowsArtefactsTab {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowsSurfaceSwitch));
        }
    }
    public bool ShowsPullRequestTab {
        get => field || IsPullRequestActive;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowsSurfaceSwitch));
        }
    }
    public bool ShowsSurfaceSwitch => ShowsTerminalTab || ShowsPullRequestTab || ShowsArtefactsTab;

    public WorkspaceTab ActiveTab {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsChatActive));
            this.RaisePropertyChanged(nameof(ShowsChat));
            this.RaisePropertyChanged(nameof(ShowsSubagent));
            this.RaisePropertyChanged(nameof(ShowsLinkedSession));
            this.RaisePropertyChanged(nameof(IsTerminalActive));
            this.RaisePropertyChanged(nameof(IsPullRequestActive));
            this.RaisePropertyChanged(nameof(ShowsPullRequestTab));
            this.RaisePropertyChanged(nameof(ShowsSurfaceSwitch));
            RaiseConnectionPresentation();
            this.RaisePropertyChanged(nameof(ShowsStartingNotice));
            this.RaisePropertyChanged(nameof(IsArtefactsActive));
            Artefacts.IsShown = IsArtefactsActive;
            PullRequests?.SetReaderVisible(value == WorkspaceTab.PullRequest);
            Terminal.SurfaceShown = IsTerminalActive;
        }
    } = WorkspaceTab.Chat;
    public bool IsChatActive => ActiveTab == WorkspaceTab.Chat;
    /// A chat surface with no view model behind it fails every visibility binding open, drawing
    /// its banners and composer as empty shells.
    public bool ShowsChat => IsChatActive && Chat is not null && Subagent is null && LinkedSession is null;
    public bool ShowsSubagent => IsChatActive && Subagent is not null;
    public bool ShowsLinkedSession => IsChatActive && LinkedSession is not null;
    public bool IsTerminalActive => ActiveTab == WorkspaceTab.Terminal;
    public bool IsPullRequestActive => ActiveTab == WorkspaceTab.PullRequest;
    public bool IsArtefactsActive => ActiveTab == WorkspaceTab.Artefacts;

    public ReactiveCommand<Unit, Unit> ShowChatCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowTerminalCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowPullRequestCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowArtefactsCommand { get; }

    public void OpenPullRequest(PullRequestSubjectDto? subject = null) {
        if (PullRequests is null) return;
        if (subject is not null) PullRequests.SelectSubject(subject);
        ActiveTab = WorkspaceTab.PullRequest;
        if (!PullRequests.IsReading) PullRequests.Refresh();
    }

    /// The app's own move to the tab, which reports nothing; the tab commands are the user's.
    public void ShowArtefacts() { if (ShowsArtefactsTab) ActiveTab = WorkspaceTab.Artefacts; }

    /// <inheritdoc cref="ShowArtefacts"/>
    public void ShowTerminal() => ActiveTab = WorkspaceTab.Terminal;

    readonly DesktopUsage _usage;

    void Choose(WorkspaceTab tab) {
        if (ActiveTab == tab) return;
        ActiveTab = tab;
        _usage.TabViewed(tab switch {
            WorkspaceTab.Chat        => SessionTab.Chat,
            WorkspaceTab.Terminal    => SessionTab.Terminal,
            WorkspaceTab.PullRequest => SessionTab.PullRequest,
            _                        => SessionTab.Artefacts,
        }, AgentOpenOrigin.ThisMachine);
    }

    void PrefillComposer(string prompt) {
        if (Chat is not { } chat) return;
        chat.Draft(prompt);
        // The prompt is in the session's own composer, which an open subagent or linked session would hide.
        CloseSubagent();
        CloseLinkedSession();
        ActiveTab = WorkspaceTab.Chat;
    }

    /// A chat card's Open: a declared document selects in the tab, a page link goes where the tab sends it.
    internal void OpenCard(ToolCard card) {
        if (card.DocumentPath is { } path) {
            if (Artefacts.OpenDocument(path)) return;
            if (Artefacts.HasDocumentOrOpenPage) { Artefacts.RequestOpen(); return; }
        }
        if (card.Url is { } url) Artefacts.OpenLink(url);
    }

    public ReactiveCommand<Unit, Unit> OpenInWebCommand { get; }
    public ReactiveCommand<Unit, Unit> StopCommand { get; }

    readonly ObservableAsPropertyHelper<string> _stopLabel;
    /// Stopping an attached agent removes the steering and leaves its session running.
    public string StopLabel => _stopLabel.Value;

    readonly CompositeDisposable _disposables = new();
    readonly SerialDisposable _lease = new();
    readonly IUrlOpener _opener;
    readonly TimeProvider _time;
    readonly IPermissionService _permissions;
    readonly SessionRuns _runs;
    /// Opens a participant's session by (sessionId, vendor); null while the workspace follows no group.
    readonly Func<string, string, IPagedTranscriptFeed>? _linkedFeeds;

    // Read by StopCommand at click time -- the DTO's own Kind decides protected-ness
    // (AgentActionService.IsProtectedKind), so Stop must see whatever the LATEST resolved dto
    // says, not a value captured once at construction.
    AgentStatusDto? _latestDto;
    AgentRow? _startingRow;
    string? _appSubject;

    public WorkspaceViewModel(
            string agentId, IDaemonClientService daemon, AgentActionService actions,
            TerminalAttachClientFactory factory, Func<ITerminalSurface> surfaceFactory, TimeProvider time,
            IUrlOpener opener, IPermissionService permissions, IWorkContextSource workContext, ILocalControlOps ops,
            IAttachmentUploader uploader, Action? requestSignIn = null, IObservable<Unit>? signInCompleted = null, IPullRequestSource? pullRequests = null, Action? linkGitHub = null,
            SessionAccessService? access = null, IObservable<bool>? localDaemonOnAppServer = null, IAgentDirectory? directory = null,
            IPlanSource? plans = null, IPlanArtifactSource? planArtifacts = null, SessionRunActivity? commands = null,
            ComposerDrafts? drafts = null, ChatFindMemory? finds = null, Func<string, Action>? inputSending = null,
            Func<string, ResumeLedgerEntry?>? resumeLedger = null, LastReads<PullRequestSnapshot>? pullRequestSnapshots = null,
            LocalTranscripts? transcripts = null, Action<string>? pullRequestLinksChanged = null, AccountReadings? readings = null,
            IMessageSenderSource? senders = null,
            IObservable<string?>? appSubject = null, IAppNotifier? notifier = null,
            IObservable<ServerLaneStatus>? serverLane = null, WorkContextLayout? workContextLayout = null,
            HandoffOutcomeReader? handoffOutcomes = null,
            IPageContentSource? pageContent = null, PageLinkRouter? pageLinks = null, IWebViewAvailability? webView = null,
            ComposerPickers? pickers = null,
            Func<bool>? inAppPages = null, IObservable<SessionModelCatalog>? models = null,
            PendingWakeUps? wakeUps = null, ChatMarks? chatMarks = null, ChatReadingPositions? readingPositions = null,
            DesktopUsage? usage = null, GroupChatServices? groupChat = null) {
        AgentId = agentId;
        _usage = usage ?? DesktopUsage.Off;
        _drafts = drafts;
        _opener = opener;
        _time = time;
        _permissions = permissions;
        Terminal = new TerminalTabViewModel(agentId, daemon, factory, surfaceFactory, time, resumeLedger) { SurfaceShown = IsTerminalActive };
        _disposables.Add(_lease);
        RetryConnectionCommand = ReactiveCommand.CreateFromTask(daemon.RestartLoopAsync);
        _disposables.Add(RetryConnectionCommand);
        var startFailure = new System.Reactive.Subjects.BehaviorSubject<string?>(null);
        var startFailureGate = new object();
        var startFailureDisposed = false;
        void PublishStartFailure(string? failure) {
            lock (startFailureGate) {
                if (!startFailureDisposed) startFailure.OnNext(failure);
            }
        }
        // Unsubscribing cannot recall an in-flight daemon callback or start completion.
        _disposables.Add(Disposable.Create(() => {
            lock (startFailureGate) {
                startFailureDisposed = true;
                startFailure.Dispose();
            }
        }));
        StartDaemonCommand = ReactiveCommand.CreateFromTask(async ct => {
            PublishStartFailure(null);
            var result = await daemon.StartDaemonAsync(ct);
            if (!result.Ok) PublishStartFailure(result.Message ?? "The daemon didn’t start.");
        });
        _disposables.Add(StartDaemonCommand);
        daemon.Status.Where(s => s.State == AttachState.Connected)
            .Subscribe(_ => PublishStartFailure(null)).DisposeWith(_disposables);
        daemon.Status.CombineLatest(StartDaemonCommand.IsExecuting, RetryConnectionCommand.IsExecuting, startFailure)
            .ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(t => {
                var (status, starting, retrying, failure) = t;
                ConnectionNotice = status.State switch {
                    AttachState.Connected => null,
                    AttachState.Unreachable when status.Reason == ExpectedDaemonRestart.Reason =>
                        SessionConnectionPresentation.Reconnecting("The daemon is restarting. Retrying automatically."),
                    AttachState.Unreachable when status.Reason == ExpectedDaemonRestart.StartingReason || starting =>
                        SessionConnectionPresentation.DaemonStarting(),
                    AttachState.Unreachable when retrying => SessionConnectionPresentation.Reconnecting(),
                    AttachState.Unreachable when status.Reason == DaemonStoppedReason =>
                        SessionConnectionPresentation.DaemonStopped(StartDaemonCommand, failure),
                    AttachState.Unreachable => SessionConnectionPresentation.Failed(RetryConnectionCommand),
                    _ => ConnectionNotice,
                };
            }).DisposeWith(_disposables);
        Terminal.WhenAnyValue(t => t.State).ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(_ => RaiseConnectionPresentation()).DisposeWith(_disposables);

        var presence = daemon.Agents.Connect()
            .Filter(dto => dto.Id == agentId)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Scan(new AgentPresence(null, false), Accumulate)
            .Replay(1)
            .RefCount();
        // A terminal status, not a removed row: a row dropped while its twin takes over on the
        // server lane is still a live session.
        Ended = presence.Where(p => p.Dto is not null)
            .Select(p => SessionStatusDots.IsTerminal(p.Dto!.Status))
            .DistinctUntilChanged()
            .SkipWhile(terminal => terminal)
            .Where(terminal => terminal)
            .Take(1)
            .Select(_ => Unit.Default);

        var runs = _runs = new SessionRuns(time);
        commands?.Track($"local:{agentId}", runs, () => Chat?.ReleaseFeed()).DisposeWith(_disposables);
        var planActivity = new PlanActivity();
        Artefacts = new ArtefactsTabViewModel(planArtifacts, planActivity, time, opener: opener,
            pageContent: pageContent, pageLinks: pageLinks, webView: webView, inAppPages: inAppPages);
        Artefacts.OpenRequested += ShowArtefacts;
        _disposables.Add(Disposable.Create(() => Artefacts.OpenRequested -= ShowArtefacts));
        // Keep the tab while a visible session's read is in flight; do not force it on for a
        // session that has never shown documents (that would flash the strip then hide it).
        Artefacts.WhenAnyValue(a => a.HasAny, a => a.IsLoading, (has, loading) => has || (loading && ShowsArtefactsTab))
            .Subscribe(show => {
                ShowsArtefactsTab = show;
                if (!show && IsArtefactsActive) ActiveTab = WorkspaceTab.Chat;
            }).DisposeWith(_disposables);
        WorkContext = new WorkContextViewModel(presence.Select(p => p.Dto), workContext, time, opener, runs, requestSignIn, signInCompleted,
            actions.OpenWorkItemInWeb, plans, planActivity, artefacts: Artefacts, serverLane: serverLane,
            canSendToAgent: () => Chat is { ShowsComposer: true, CanSendText: true },
            sendToAgent: text => Chat?.SendTextAsync(text) ?? Task.FromResult(false),
            canDraftForAgent: () => Chat is { ShowsComposer: true }, draftForAgent: PrefillComposer, models: models,
            layout: workContextLayout);
        _showsProgressiveDisclosure = Observable.Switch(this.WhenAnyValue(w => w.IsChatActive, w => w.Chat, w => w.Subagent, w => w.LinkedSession,
                (active, chat, subagent, linked) => active ? linked?.Chat ?? subagent?.Chat ?? chat : null)
            .Select(static chat => chat is null ? Observable.Return(false) : chat.WhenAnyValue(c => c.HasProgressiveDisclosureMarks)))
            .ToProperty(this, w => w.ShowsProgressiveDisclosure)
            .DisposeWith(_disposables);
        WorkContext.HasWorkspaceNotice = HasConnectionNotice;
        WorkContext.RunOpened += OpenSubagent;
        _disposables.Add(Disposable.Create(() => WorkContext.RunOpened -= OpenSubagent));
        WorkContext.LinkedSessionOpened += OpenLinkedSession;
        _disposables.Add(Disposable.Create(() => WorkContext.LinkedSessionOpened -= OpenLinkedSession));
        GroupChatSession? group = null;
        GroupChatSeam? seam = null;
        GroupParticipantsViewModel? participants = null;
        ContinueWithViewModel? continueWith = null;
        InviteChoicesViewModel? invite = null;
        if (groupChat is not null) {
            var row = groupChat.Directory.Rows.Connect()
                .Filter(r => r.Key == $"local:{agentId}")
                .SelectMany(changes => changes.Where(c => c.Reason != ChangeReason.Remove).Select(c => c.Current));
            group = new GroupChatSession(row, groupChat.Client, groupChat.Lane, groupChat.Availability, time, LogGroupChat, groupChat.Held)
                .DisposeWith(_disposables);
            seam = new GroupChatSeam(group, groupChat.Directory,
                PinnedDaemon(daemon, groupChat).Select(d => (IReadOnlyDictionary<string, string[]>?)d?.HostedVendorCapabilities));
            continueWith = ContinueWithFor(daemon, group, groupChat).DisposeWith(_disposables);
            invite = new InviteChoicesViewModel(group, groupChat.Client, groupChat.RemoteAgents.Daemons,
                daemon.Snapshots.Select(s => s.Daemon.UserSubject), groupChat.ModelCatalog,
                new PlainSessionInvite(agentId, continueWith.WhenAnyValue(c => c.IsOffered), daemon.Snapshots.Select(s => s.Daemon.Name)))
                .DisposeWith(_disposables);
            participants = new GroupParticipantsViewModel(group, groupChat.Client, HostedHarnessCatalog.LabelFor, invite).DisposeWith(_disposables);
            WorkContext.Participants = participants;
            WorkContext.BringIn = new BringInAgentViewModel(participants, invite, continueWith).DisposeWith(_disposables);
            _linkedFeeds = (sessionId, vendor) => groupChat.OpenSession(sessionId, vendor, time, LogGroupChat);
        }
        // An open subagent belongs to the transcript it was opened from.
        presence.Select(p => p.Dto?.TranscriptPath).SkipWhile(path => path is null).DistinctUntilChanged().Skip(1)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(_ => CloseSubagent()).DisposeWith(_disposables);
        PullRequests = pullRequests is null ? null : new PullRequestContextViewModel(presence.Select(p => p.Dto), pullRequests, time, opener,
            () => ActiveTab = WorkspaceTab.PullRequest, requestSignIn, linkGitHub, signInCompleted, () => WorkContext.PrimaryRepository,
            snapshots: pullRequestSnapshots, linksChanged: pullRequestLinksChanged, requestFix: PrefillComposer, canRequestFix: () => Chat is { ShowsComposer: true });
        WorkContext.PullRequests = PullRequests;
        if (PullRequests is { } context)
            context.HasPullRequestChanges.CombineLatest(context.WhenAnyValueUnsafe(pr => pr.HasListed), (has, listed) => (has, listed))
                .Subscribe(state => {
                    ShowsPullRequestTab = state.has;
                    if (!state.has && IsPullRequestActive && state.listed) ActiveTab = WorkspaceTab.Chat;
                }).DisposeWith(_disposables);
        daemon.Status.Select(status => status.State).DistinctUntilChanged().Skip(1)
            .Where(state => state == AttachState.Connected).ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(_ => PullRequests?.Reconnected()).DisposeWith(_disposables);
        // The pull requests read the app's server, so its coming back is what clears a failed discovery.
        serverLane?.Select(s => s.State).DistinctUntilChanged().Skip(1)
            .Where(state => state == ServerLaneState.Connected).ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(_ => PullRequests?.ServerReconnected()).DisposeWith(_disposables);

        presence.Select(p => p.Dto).Subscribe(dto => {
            _latestDto = dto;
            // Only Claude Code files a subagent's transcript beside its parent's, so only its rows open here.
            runs.OpensSubagents = dto is not null && FilesSubagentsBesideItself(dto);
        }).DisposeWith(_disposables);

        // Replays through presence, which the cards pipeline relies on: its filter admits nothing
        // until a first session id arrives.
        var sessionIds = presence.Select(p => p.Dto?.SessionId).DistinctUntilChanged();

        // An ACP-hosted agent's question reaches the app only over the server lane, in this
        // session's chat group, local agent or not — so a local workspace joins it too. A local
        // agent the server never registered answers Denied; nothing here reads the verdict, which
        // is what keeps that invisible. The join is scoped to the app's own server: on any other
        // server this id names a different session, and joining its group would deliver that
        // session's prompts into this pane.
        if (access is not null)
            sessionIds
                .CombineLatest(localDaemonOnAppServer ?? Observable.Return(true), (sessionId, onAppServer) => onAppServer ? sessionId : null)
                .DistinctUntilChanged()
                .Subscribe(sessionId => _lease.Disposable = sessionId is null ? Disposable.Empty : access.Acquire(sessionId))
                .DisposeWith(_disposables);

        // The daemon cache emits nothing for an agent it has not published, so the pending row
        // is combined with an explicit empty presence rather than waiting on the first dto.
        var pendingRow = directory is null
            ? Observable.Return<AgentRow?>(null)
            : directory.Rows.Connect()
                .Filter(row => row.Id == agentId && row.Origin == AgentOrigin.Pending)
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .QueryWhenChanged(query => query.Items.FirstOrDefault())
                .StartWith((AgentRow?)null);
        var header = presence.StartWith(new AgentPresence(null, false))
            .CombineLatest(pendingRow, (p, row) => (p.Dto, Row: p.Dto is null ? row : null));

        var titles = header.Select(h => h.Dto is not null ? TitleFor(h.Dto) : h.Row?.Title ?? TitleFor(null));
        _title = titles
            .ToProperty(this, x => x.Title, TitleFor(null))
            .DisposeWith(_disposables);

        // The daemon renames as its own account, so it must be the app's account on the app's
        // server; a private agent makes no per-agent server calls at all, and an ended one has no
        // title loop left to hold the rename.
        var subject = (appSubject ?? Observable.Return<string?>(null)).DistinctUntilChanged().Replay(1).RefCount();
        subject.Subscribe(s => _appSubject = s).DisposeWith(_disposables);
        var canRename = Observable.CombineLatest(
                daemon.Status.Select(s => s.State == AttachState.Connected && s.Capabilities?.Contains(RenameWire.Capability) == true),
                localDaemonOnAppServer ?? Observable.Return(false),
                daemon.Snapshots.Select(s => s.Daemon.UserSubject).StartWith((string?)null),
                subject,
                presence.Select(p => p is { SessionEnded: false, Dto: { IsPrivate: false, SessionId.Length: > 0 } }),
                (capable, onAppServer, daemonSubject, viewer, agent) =>
                    capable && onAppServer && agent && viewer is not null && daemonSubject == viewer)
            .ObserveOn(RxSchedulers.MainThreadScheduler);
        TitleEditor = new SessionTitleEditorViewModel(titles, canRename, async (title, ct) => {
            var ack = await ops.RenameSessionAsync(new SessionRenameDto(agentId, title, _appSubject), ct);
            return new SessionRenameResult(ack.Ok, ack.Title, ack.Ok ? null : ack.Reason);
        }, notifier ?? new AppNotifier()).DisposeWith(_disposables);
        _repoLabelText = header.Select(h => h.Dto is not null ? CheckoutLabelFor(h.Dto) : h.Row is { } row ? RepoLabel.Leaf(row.RepoPath) : CheckoutLabelFor(null))
            .ToProperty(this, x => x.RepoLabelText, CheckoutLabelFor(null))
            .DisposeWith(_disposables);
        _stopLabel = header.Select(h => h.Dto?.Kind == AgentActionService.AttachedKind ? AttachedAgentCopy.DisconnectSteering : "Stop")
            .ToProperty(this, x => x.StopLabel, "Stop")
            .DisposeWith(_disposables);
        _hasAgent = header.Select(h => h.Dto is not null)
            .ToProperty(this, x => x.HasAgent, initialValue: false)
            .DisposeWith(_disposables);
        _isStarting = header.Select(h => h.Row is not null)
            .ToProperty(this, x => x.IsStarting, initialValue: false)
            .DisposeWith(_disposables);
        _showsStop = header.Select(h => h.Dto is not null || h.Row is not null)
            .ToProperty(this, x => x.ShowsStop, initialValue: false)
            .DisposeWith(_disposables);
        header.Subscribe(h => _startingRow = h.Row).DisposeWith(_disposables);
        _startingText = header.Select(h => h.Row is { } row ? LaunchStages.StartingText(row.Vendor, row.LaunchStage) : "")
            .ToProperty(this, x => x.StartingText, initialValue: "")
            .DisposeWith(_disposables);
        this.WhenAnyValue(vm => vm.IsStarting, vm => vm.StartingText).Subscribe(_ => {
            this.RaisePropertyChanged(nameof(StartingNotice));
            this.RaisePropertyChanged(nameof(ShowsStartingNotice));
            WorkContext.HasWorkspaceNotice = HasConnectionNotice || IsStarting;
        }).DisposeWith(_disposables);
        var showsTerminal = presence.Select(p => p.Dto is not null && HostedHarnessCatalog.ShowsTerminal(p.Dto.HasTerminal, p.Dto.Vendor));
        _showsTerminalTab = showsTerminal
            .ToProperty(this, x => x.ShowsTerminalTab, initialValue: false)
            .DisposeWith(_disposables);
        showsTerminal.Subscribe(_ => this.RaisePropertyChanged(nameof(ShowsSurfaceSwitch)))
            .DisposeWith(_disposables);
        // ShowTerminalCommand is unguarded — a caller can select the tab before any dto says whether
        // this agent has one — so presence clamps it back rather than leaving a blank pane in front.
        showsTerminal.Subscribe(shows => {
            if (!shows && IsTerminalActive) ActiveTab = WorkspaceTab.Chat;
        }).DisposeWith(_disposables);
        _sessionEnded = presence.Select(p => p.SessionEnded)
            .ToProperty(this, x => x.SessionEnded, initialValue: false)
            .DisposeWith(_disposables);
        _sessionId = presence.Select(p => p.Dto?.SessionId)
            .ToProperty(this, x => x.SessionId, initialValue: null)
            .DisposeWith(_disposables);
        _lastStatus = presence.Select(p => p.Dto?.Status)
            .ToProperty(this, x => x.LastStatus, initialValue: null)
            .DisposeWith(_disposables);

        presence
            .Where(p => p.Dto is not null && !LacksRuntimeMetadata(p.Dto))
            .Take(1)
            .Subscribe(p => {
                var dto = p.Dto!;
                var (projection, note) = ChatTranscriptSource.Resolve(dto);
                var hasTerminal = HostedHarnessCatalog.ShowsTerminal(dto.HasTerminal, dto.Vendor);
                ChatInput input = hasTerminal
                    ? new TerminalChatInput(Terminal, agentId, daemon, ops, presence)
                    : new LocalFrameChatInput(agentId, daemon, ops, presence);
                var groupInput = group is null || groupChat is null ? null
                    : new GroupChatInput(input, group, groupChat.Client, HostedHarnessCatalog.LabelFor,
                        PinnedDaemon(daemon, groupChat).Select(d => (IReadOnlyDictionary<string, string[]>?)d?.HostedVendorCapabilities), invite);
                if (groupInput is not null) input = groupInput;
                var turns = group is null || groupChat is null ? null
                    : new GroupTurnsViewModel(group, groupChat.Client, HostedHarnessCatalog.LabelFor, text => Chat?.Draft(text), seam)
                        .DisposeWith(_disposables);
                Chat = new ChatTabViewModel(
                    agentId, daemon, input, uploader, projection, opener, time, permissions, runs, note, seam?.SessionIds(sessionIds) ?? sessionIds,
                    localDaemonOnAppServer, planActivity, OpenCard, drafts, transcripts,
                    senders, readings?.Local, readings?.Clock, signInCompleted,
                    handoffOutcome: handoffOutcomes is null ? null : Observable.Switch(sessionIds
                        .Select(sid => HandoffOutcomeReader.CardFor(handoffOutcomes, sid))),
                    openLink: Artefacts.OpenLink, findMemory: finds, models: models, wakeUps: wakeUps, chatMarks: chatMarks, readingPositions: readingPositions, usage: _usage,
                    viewerAccess: presence.Select(p => AgentViewerAccess.Unrestricted with { AtTerminal = p.Dto?.Kind == AgentActionService.AttachedKind })
                        .DistinctUntilChanged(),
                    cardAgentIds: seam?.CardAgentIds(agentId), groupChat: seam,
                    groupSessions: _linkedFeeds is not { } linked ? null : id => linked(id, participants?.VendorOf(id) ?? dto.Vendor)) {
                    ShowTerminal = hasTerminal ? () => ActiveTab = WorkspaceTab.Terminal : null,
                    InputSending = inputSending,
                    Reclaimer = HeapReclaimer.Shared,
                    WorkspaceNotice = ConnectionNotice,
                    Picker = pickers?.Create(presence.Select(p =>
                            p.Dto is { } dto && (CheckoutLabel.CheckoutPathFor(dto) ?? dto.RepoPath) is { Length: > 0 } checkout
                                ? new ComposerContext(checkout, HarnessId.From(dto.Vendor), agentId)
                                : null), groupInput?.Participants, groupInput is null ? null : groupInput.Pick)
                        .DisposeWith(_disposables),
                    ContinueWith = continueWith,
                    GroupTurns = turns,
                    CrewBar = turns is null || group is null || groupChat is null || participants is null ? null
                        : new GroupCrewBarViewModel(group, groupChat.Client, HostedHarnessCatalog.LabelFor, participants, turns, invite,
                            handle => Chat?.Address(handle), time, GroupCrewBarViewModel.EverySecond()).DisposeWith(_disposables),
                };
                Chat.Tasks.RunOpened += OpenSubagent;
                _disposables.Add(Disposable.Create(() => Chat.Tasks.RunOpened -= OpenSubagent));
                WorkContext.Topics = Chat.Topics;
                WorkContext.Bookmarks = Chat.Bookmarks;
                Chat.Topics.Revealing += ShowTopic;
                _disposables.Add(Disposable.Create(() => Chat.Topics.Revealing -= ShowTopic));
                if (PullRequests is { } fixHost)
                    Chat.WhenAnyValue(chat => chat.ShowsComposer).Subscribe(_ => fixHost.FixAvailabilityChanged()).DisposeWith(_disposables);
                Chat.WhenAnyValue(chat => chat.ShowsComposer, chat => chat.CanSendText, (_, _) => Unit.Default)
                    .Subscribe(_ => WorkContext.AgentInputAvailabilityChanged()).DisposeWith(_disposables);
            })
            .DisposeWith(_disposables);

        ShowChatCommand = ReactiveCommand.Create(() => Choose(WorkspaceTab.Chat));
        ShowTerminalCommand = ReactiveCommand.Create(() => Choose(WorkspaceTab.Terminal));
        ShowPullRequestCommand = ReactiveCommand.Create(() => { if (ShowsPullRequestTab) Choose(WorkspaceTab.PullRequest); });
        _disposables.Add(ShowChatCommand);
        _disposables.Add(ShowTerminalCommand);
        _disposables.Add(ShowPullRequestCommand);
        ShowArtefactsCommand = ReactiveCommand.Create(() => { if (ShowsArtefactsTab) Choose(WorkspaceTab.Artefacts); });
        _disposables.Add(ShowArtefactsCommand);

        OpenInWebCommand = ReactiveCommand.Create(() => actions.OpenInWeb(agentId));
        _disposables.Add(OpenInWebCommand);

        var stopKey = AgentActionService.StopKey(AgentOrigin.Local, agentId);
        var canStop = presence.StartWith(new AgentPresence(null, false)).Select(p => !p.SessionEnded)
            .CombineLatest(actions.StopsInFlight, (alive, inFlight) => alive && !inFlight.Contains(stopKey));
        StopCommand = ReactiveCommand.Create(() => {
            var dto = _latestDto;
            // UnresolvedKind fails safe as protected (AgentActionService.IsProtectedKind treats
            // anything other than exactly "agent" as protected) -- a Stop click before the first dto
            // ever arrives must never default to a kind that skips the confirm-then-force seam.
            var row   = _startingRow;
            var kind  = dto?.Kind ?? row?.Kind ?? UnresolvedKind;
            var label = dto?.Kind == AgentActionService.AttachedKind ? AttachedAgentCopy.SteeredSession
                      : dto is not null ? $"{dto.Kind} · {dto.Vendor} · {RepoLabel.Leaf(dto.RepoPath)}"
                      : row is not null ? $"{row.Kind} · {row.Vendor} · {RepoLabel.Leaf(row.RepoPath)}"
                      : agentId;
            actions.RequestStop(agentId, label, kind);
        }, canStop);
        _disposables.Add(StopCommand);
    }

    /// A resuming row the daemon has no runtime answers for; the reader and input chosen from it would be
    /// the older-daemon fallbacks, for good. A resume publishes the agent with them. An interrupted row
    /// is not held back: it may stay interrupted for its whole retention, and a fallback chat beats none.
    static bool LacksRuntimeMetadata(AgentStatusDto dto) =>
        dto is { Status: "Resuming", HasTerminal: null, TranscriptFormat: null };

    static AgentPresence Accumulate(AgentPresence state, IChangeSet<AgentStatusDto, string> changes) {
        var dto = state.Dto;
        var ended = state.SessionEnded;
        foreach (var change in changes) {
            if (change.Reason == ChangeReason.Remove) { ended = true; continue; } // dto stays frozen
            dto = change.Current;
            // The latest row decides, not the first end seen: a resume brings an ended agent back under its id.
            ended = SessionStatusDots.IsTerminal(dto.Status);
        }
        return new AgentPresence(dto, ended);
    }

    /// `repo / checkout`, with the marker for a borrowed reviewer; the repository alone from an
    /// older daemon.
    internal static string CheckoutLabelFor(AgentStatusDto? dto) {
        if (dto?.Kind == AgentActionService.AttachedKind) return AttachedAgentCopy.SteeredSession;
        var repo = RepoLabel.Leaf(dto?.RepoPath);
        if (dto is null || CheckoutLabel.CheckoutPathFor(dto) is not { } checkout) return repo;

        var label = $"{repo} / {CheckoutLabel.Format(checkout, dto.RepoPath ?? "")}";

        return dto.WorkLocation == WorkLocationText.Borrowed ? $"{label} · borrowed" : label;
    }

    static string TitleFor(AgentStatusDto? dto) => dto?.Title ?? RepoLabel.Leaf(dto?.RepoPath);

    readonly ComposerDrafts? _drafts;

    public void HandDraftTo(AgentOrigin origin) {
        if (_drafts is null) return;
        // Taken before the move: the move tells this composer its draft is gone, and an emptied box no longer names
        // the send it showed, so the send's text would land in the moved draft twice.
        IReadOnlyList<QueuedChatMessage> sends = [];
        QueuedChatMessage? inComposer = null;
        if (Chat is { } chat) (sends, inComposer) = chat.TakeUnconfirmedSends();
        _drafts.Move(AgentOrigin.Local, origin, AgentId);
        _drafts.Return(origin, AgentId, sends, inComposer);
    }

    /// A subagent's transcript sits beside its parent's on this machine, written as it runs.
    void OpenSubagent(RunRow row) {
        // Only Claude Code files a subagent's transcript beside its parent's.
        if (row.AgentId is not { } subagentId || _latestDto is not { TranscriptPath: { } parentPath } dto || !FilesSubagentsBesideItself(dto)
            || TranscriptChat.ForSubagent(dto.Vendor) is not { } projection) return;
        var path   = ClaudeSubagentFiles.TranscriptPath(parentPath, subagentId);
        var logged = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        CloseLinkedSession();
        ReplaceSubagent(new SubagentPaneViewModel(
            _runs, row, Title, AgentOrigin.Local, AgentId, dto.Vendor, path,
            key => new LocalTranscriptFeed(key, projection, subagentId, _time,
                reason => { if (logged.TryAdd(reason, 0)) Console.Error.WriteLine($"kcap: subagent transcript: {reason}"); }, Chat?.ReadingPositions),
            _opener, _time, _permissions, CloseSubagent, _usage, Chat?.ReadingPositions));
        ActiveTab = WorkspaceTab.Chat;
    }

    /// Claude Code's own transcript, known and not a journal the daemon writes for it.
    static bool FilesSubagentsBesideItself(AgentStatusDto dto) =>
        dto is { Vendor: "claude", TranscriptPath: not null } && dto.TranscriptFormat != TranscriptFormats.Envelopes;

    void CloseSubagent() => ReplaceSubagent(null);

    void ShowTopic() {
        CloseSubagent();
        CloseLinkedSession();
        ActiveTab = WorkspaceTab.Chat;
    }

    void OpenLinkedSession(string sessionId, string title) {
        if (_linkedFeeds is not { } open || (WorkContext.Participants?.VendorOf(sessionId) ?? _latestDto?.Vendor) is not { } vendor) return;
        CloseSubagent();
        ReplaceLinkedSession(new LinkedSessionPaneViewModel(sessionId, title, vendor, id => open(id, vendor),
            _opener, _time, _permissions, CloseLinkedSession));
        ActiveTab = WorkspaceTab.Chat;
    }

    void CloseLinkedSession() => ReplaceLinkedSession(null);

    /// Pinned to this machine's daemon: its own snapshot names the harnesses, the server's listing its capabilities.
    ContinueWithViewModel ContinueWithFor(IDaemonClientService daemon, GroupChatSession group, GroupChatServices groupChat) {
        var info = daemon.Snapshots.Select(s => s.Daemon);
        return new ContinueWithViewModel(AgentId, group, groupChat.Client, info.Select(d => d.SupportedVendors),
            PinnedDaemon(daemon, groupChat).Select(d => d?.Capabilities),
            info.Select(d => d.Name), groupChat.ModelCatalog, () => Chat?.ComposerText ?? "",
            () => { if (Chat is { } chat) chat.ComposerText = ""; });
    }

    /// This machine's daemon as the server lists it; null until listed.
    static IObservable<DaemonInfo?> PinnedDaemon(IDaemonClientService daemon, GroupChatServices groupChat) =>
        daemon.Snapshots.Select(s => s.Daemon).CombineLatest(groupChat.RemoteAgents.Daemons, (own, listed) => listed.FirstOrDefault(d => d.Name == own.Name
            && (own.UserSubject is null || d.OwnerUserId == own.UserSubject)));

    static void LogGroupChat(string note) => Console.Error.WriteLine($"kcap: group chat: {note}");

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

    /// Disposes this workspace's own daemon-cache projections, then tears down Chat (if built), the
    /// work-context pane, and Terminal last -- the caller that closes a workspace tab calls this once.
    public async Task TeardownAsync() {
        _disposables.Dispose();
        if (PullRequests is { } pullRequests) await pullRequests.TeardownAsync();
        if (Chat is { } chat) await chat.TeardownAsync();
        if (Subagent is { } subagent) await subagent.TeardownAsync();
        if (LinkedSession is { } linked) await linked.TeardownAsync();
        await WorkContext.TeardownAsync();
        await Artefacts.TeardownAsync();
        await Terminal.TeardownAsync();
    }
}
