using Capacitor.App.Tests.Unit.Services;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using Capacitor.App.Services;
using Capacitor.App.Services.Update;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.Onboarding;
using Capacitor.App.ViewModels.Pages;
using Capacitor.App.ViewModels.Pages.WorkItemPage;
using Capacitor.App.Views;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Commands;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.PullRequests;
using Capacitor.Telemetry.Catalog;
using Capacitor.Remote.Models;
using DynamicData;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Enums;
using static Capacitor.Tests.Helpers.FakeDaemonClientService;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// Scripted IDaemonClientService fake (FakeDaemonClientService) — subject-backed
/// Status/Snapshots/Agents — so VM tests drive exact event sequences without a real daemon.
/// All tests here touch RxSchedulers (the VM's WhenActivated projections use
/// RxSchedulers.MainThreadScheduler), so every test runs inside
/// AvaloniaSession.WithImmediateRxScheduler and carries [NotInParallel("AvaloniaSession")].
public class MainWindowViewModelTests {
    // Real AppNotifier: these tests do not exercise toasts, but AgentActionService needs one.
    static (AgentActionService Actions, IAppNotifier Notifier) NewActions(FakeDaemonClientService service) {
        var notifier = new AppNotifier();
        var actions = new AgentActionService(new ScriptedLocalControlOps(), notifier, new RecordingOpener(), service.SnapshotsSubject, CancellationToken.None, NeverConfirm.Confirm);
        return (actions, notifier);
    }

    sealed class UnusedLaunchClient : ILaunchClient {
        public Task<IReadOnlySet<string>?> GetLaunchFeaturesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>?>(System.Collections.Frozen.FrozenSet<string>.Empty);
        public Task<LaunchOutcome> StartAsync(LaunchRequest request, CancellationToken ct) =>
            Task.FromResult(new LaunchOutcome(false, null, "unexpected launch"));
    }

    sealed record StubPage(PageKey Key) : IPage {
        public void Dispose() { }
    }

    /// The view-state/rail-wiring tests' standard construction: a VM over the fake service, with
    /// an optional workspace factory and rail.
    static MainWindowViewModel NewVm(
            FakeDaemonClientService service, Func<string, WorkspaceViewModel>? workspaceFactory = null,
            SessionRailViewModel? rail = null, Func<string, AgentOrigin?>? originOf = null,
            Func<string, RemoteSessionViewModel?>? remoteWorkspaceFactory = null,
            Action<Func<Task>>? trackWorkspaceTeardown = null, IAgentDirectory? directory = null,
            Action<FeedbackCategory>? openFeedback = null, IUrlOpener? opener = null,
            Func<string, RemoteSessionViewModel?>? serverWorkspaceFactory = null, TimeProvider? time = null,
            IServerSessionsService? sessions = null, DesktopUsage? usage = null, Func<PageKey, IPage?>? pages = null,
            WorkItemMainSessions? mainSessions = null) {
        return new MainWindowViewModel(
            service, CancellationToken.None, TestActivity.New(), time ?? TimeProvider.System,
            trackWorkspaceTeardown: trackWorkspaceTeardown,
            workspaceFactory: workspaceFactory, rail: rail,
            originOf: originOf, remoteWorkspaceFactory: remoteWorkspaceFactory, directory: directory,
            openFeedback: openFeedback, opener: opener, serverWorkspaceFactory: serverWorkspaceFactory, sessions: sessions,
            usage: usage, pages: pages, mainSessions: mainSessions);
    }

    /// A real WorkspaceViewModel over the fake service and scripted attach/surface fakes — same
    /// pieces WorkspaceNavigationTests.NewNav wires, just without its Nav bookkeeping.
    /// A window wired to a launcher pane: the Start/Reconnect buttons live on the pane, so their
    /// visibility is read where LauncherPaneView binds it.
    static (MainWindowViewModel Vm, HomeViewModel Home, TempDir Tmp) WithLauncher(
            FakeDaemonClientService service, IObservable<bool>? movingToWindowsService = null) {
        var tmp = TempDir.WithPathTo("app-state.json", out var path);
        var home = new HomeViewModel(
            service, new AppStateStore(path), new UnusedLaunchClient(),
            () => Task.FromResult(Array.Empty<string>()), TimeProvider.System);
        var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System, home: home,
            movingToWindowsService: movingToWindowsService);
        return (vm, home, tmp);
    }

    static WorkspaceViewModel NewWorkspace(FakeDaemonClientService service, string agentId, IPullRequestSource? pullRequests = null, ComposerDrafts? drafts = null,
            ScriptedLocalControlOps? ops = null, FakeTimeProvider? time = null) {
        var (actions, _) = NewActions(service);
        var attach = new FakeTerminalAttachClientFactory();
        return new WorkspaceViewModel(
            agentId, service, actions, attach.Factory, () => new FakeTerminalSurface(), time ?? new FakeTimeProvider(), new RecordingOpener(),
            new FakePermissionService(), new FakeWorkContextSource(), ops ?? new ScriptedLocalControlOps(), new NoAttachmentUploader(), pullRequests: pullRequests, drafts: drafts);
    }

    static HistoryImportRun ImportRun(int expected, int passes) =>
        new(expected, 2, "from the last 90 days", passes, action => action());

    static ImportRequest Pass() => new(ImportScopeChoice.Repo, null, [], ["a/b"]);

    /// After setup closes, the main window keeps counting against the total setup showed, and its bar moves as sessions settle.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_running_import_keeps_its_total_and_progress_after_setup() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var gate = new TaskCompletionSource<StreamingResult>();
            Action<StreamedLine>? emit = null;
            var run = ImportRun(94, 1);
            var vm = new MainWindowViewModel(
                new FakeDaemonClientService(), CancellationToken.None, TestActivity.New(), TimeProvider.System, historyImport: run);
            using var activation = vm.Activator.Activate();
            var shown = ProgressShown(vm);

            run.Start(new FakeKcapCli { ImportBehavior = (_, onLine, _) => { emit = onLine; return gate.Task; } }, [Pass()]);
            for (var i = 0; i < 46; i++) emit!(new StreamedLine(ProcessStreamKind.Stdout, $"  Loading s{i} (claude)"));

            await Assert.That(vm.HistoryImportBanner!.Status).IsEqualTo("Importing history · 46 of 94 sessions processed");
            await Assert.That(shown.LastOrDefault()).IsEqualTo(100.0 * 46 / 94);

            gate.SetResult(new StreamingResult(0, false, []));
            await run.Completion;
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_single_session_import_reads_in_the_singular() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var gate = new TaskCompletionSource<StreamingResult>();
            Action<StreamedLine>? emit = null;
            var run = ImportRun(1, 1);
            var vm = new MainWindowViewModel(
                new FakeDaemonClientService(), CancellationToken.None, TestActivity.New(), TimeProvider.System, historyImport: run);
            using var activation = vm.Activator.Activate();

            run.Start(new FakeKcapCli { ImportBehavior = (_, onLine, _) => { emit = onLine; return gate.Task; } }, [Pass()]);
            emit!(new StreamedLine(ProcessStreamKind.Stdout, "  Loading s0 (claude)"));

            await Assert.That(vm.HistoryImportBanner!.Status).IsEqualTo("Importing history · 1 of 1 session processed");

            gate.SetResult(new StreamingResult(0, false, []));
            await run.Completion;

            await Assert.That(vm.HistoryImportBanner!.Status).IsEqualTo("History imported · 1 session processed");
            await Assert.That(vm.HistoryImportBanner.IsVisible).IsTrue();
        });
    }

    /// With no total to count against, the bar moves when a pass completes, even if no session settled in it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Without_a_total_the_bar_follows_completed_passes() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var gate = new TaskCompletionSource<StreamingResult>();
            var run = ImportRun(0, 2);
            var vm = new MainWindowViewModel(
                new FakeDaemonClientService(), CancellationToken.None, TestActivity.New(), TimeProvider.System, historyImport: run);
            using var activation = vm.Activator.Activate();
            var shown = ProgressShown(vm);

            var calls = 0;
            run.Start(new FakeKcapCli {
                ImportBehavior = (_, _, _) => ++calls < 2 ? Task.FromResult(new StreamingResult(0, false, [])) : gate.Task,
            }, [Pass(), Pass()]);

            await Assert.That(shown.LastOrDefault()).IsEqualTo(50.0);

            gate.SetResult(new StreamingResult(0, false, []));
            await run.Completion;
        });
    }

    /// <summary>An import started after the window opened takes the banner, and the banner follows that run
    /// rather than the one it showed before.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_import_started_after_the_window_opened_takes_the_banner() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var vm = new MainWindowViewModel(new FakeDaemonClientService(), CancellationToken.None, TestActivity.New(), TimeProvider.System);
            using var activation = vm.Activator.Activate();
            await Assert.That(vm.HistoryImportBanner).IsNull();

            var gate = new TaskCompletionSource<StreamingResult>();
            Action<StreamedLine>? emit = null;
            var run = ImportRun(3, 1);
            vm.ShowHistoryImport(run);
            var shown = ProgressShown(vm);
            run.Start(new FakeKcapCli { ImportBehavior = (_, onLine, _) => { emit = onLine; return gate.Task; } }, [Pass()]);
            emit!(new StreamedLine(ProcessStreamKind.Stdout, "  Loading s0 (copilot)"));

            await Assert.That(vm.HistoryImportBanner!.Status).IsEqualTo("Importing history · 1 of 3 sessions processed");
            await Assert.That(shown.LastOrDefault()).IsEqualTo(100.0 / 3);

            gate.SetResult(new StreamingResult(0, false, []));
            await run.Completion;
            await Assert.That(vm.HistoryImportBanner.Status).IsEqualTo("History imported · 1 session processed");
        });
    }

    /// Every value the window announced for its import bar, in order.
    static List<double> ProgressShown(MainWindowViewModel vm) {
        var shown = new List<double>();
        vm.HistoryImportBanner!.PropertyChanged += (_, e) => {
            if (e.PropertyName == nameof(HistoryImportBannerViewModel.Progress)) shown.Add(vm.HistoryImportBanner.Progress);
        };
        return shown;
    }

    /// The rail leaves an open session to its cards by this id, so a remote workspace opened
    /// before the registry names its session must still publish the id once it arrives.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_open_session_id_follows_a_remote_session_that_arrives_after_the_open() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var workspace = host.New("a1");
            var vm = NewVm(new FakeDaemonClientService(),
                remoteWorkspaceFactory: _ => workspace,
                trackWorkspaceTeardown: teardown => _ = teardown(), directory: host.Directory);
            string? open = "unset";
            using var sub = vm.OpenSessionId.Subscribe(id => open = id);

            vm.OpenSession("a1", AgentOrigin.Remote);
            await Assert.That(open).IsNull();

            host.Directory.Rows.AddOrUpdate(AgentRow.FromRemote(new AgentInstanceDto {
                AgentId = "a1", SessionId = "s1", Status = "Running", DaemonName = "work-mac", OwnerUserId = "u1",
                Vendor = "claude", RegisteredAt = DateTime.UtcNow,
            }));
            await Assert.That(open).IsEqualTo("s1");
        });
    }

    /// A remote launch opens on its placeholder, which the launcher's failure wording would sit
    /// behind; once the registry has listed the agent, a trailing failure report leaves it open.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    [NotInParallel("AvaloniaSession")]
    public async Task A_failed_remote_launch_closes_only_a_workspace_still_on_its_placeholder(bool placeholder) {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            var vm = NewVm(new FakeDaemonClientService(),
                remoteWorkspaceFactory: id => placeholder ? host.NewPlaceholder(id) : host.New(id),
                trackWorkspaceTeardown: teardown => _ = teardown(), directory: host.Directory);
            vm.OpenSession("a1", AgentOrigin.Remote);
            await Assert.That(vm.CurrentWorkspace).IsNotNull();

            vm.CloseFailedLaunch("a1");

            await Assert.That(vm.CurrentWorkspace is null).IsEqualTo(placeholder);
        });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel("AvaloniaSession")]
    public async Task An_origin_handoff_keeps_the_explicit_pr_choice(bool startRemote) {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            var source = new FakePullRequestSource(new FakeTimeProvider());
            var service = new FakeDaemonClientService();
            var dto = WorkspaceFixtures.Agent("a1", "claude", hasTerminal: false, "/repos/kcap-cli", sessionId: "s1");
            service.Agents.AddOrUpdate(dto);
            var localRow = AgentRow.FromLocal(dto, new RepoIdentity("path:/repos/kcap-cli", "kcap-cli"));
            if (!startRemote) host.Directory.Rows.AddOrUpdate(localRow);
            var vm = NewVm(service,
                workspaceFactory: id => NewWorkspace(service, id, source),
                originOf: _ => startRemote ? AgentOrigin.Remote : AgentOrigin.Local,
                remoteWorkspaceFactory: id => host.New(id, "s1", source),
                trackWorkspaceTeardown: teardown => _ = teardown(), directory: host.Directory);
            try {
                vm.OpenSessionPullRequest("a1", startRemote ? AgentOrigin.Remote : AgentOrigin.Local, PullRequestWire.Subject(source.Links[0]));
                var before = vm.CurrentWorkspace switch {
                    WorkspaceViewModel local => local.PullRequests!,
                    RemoteSessionViewModel remote => remote.PullRequests!,
                    _ => throw new InvalidOperationException(),
                };
                before.SetForeground(true);
                await WorkspaceFixtures.WaitUntilAsync(() => before is { CanReveal: true, IsReading: false }, what: "chosen PR");
                await Assert.That(before.Selected!.Subject.Number).IsEqualTo(1);
                if (startRemote) {
                    host.Directory.ProvenTwins.Add("a1");
                    host.Directory.Rows.AddOrUpdate(localRow);
                    host.Directory.Rows.Remove("remote:a1");
                } else {
                    host.Directory.Rows.AddOrUpdate(AgentRow.FromRemote(new AgentInstanceDto {
                        AgentId = "a1", SessionId = "s1", Status = "Running", DaemonName = "work-mac", OwnerUserId = "u1", Vendor = "claude",
                    }));
                    host.Directory.Rows.Remove("local:a1");
                }
                var after = vm.CurrentWorkspace switch {
                    WorkspaceViewModel local when startRemote && local.IsPullRequestActive => local.PullRequests!,
                    RemoteSessionViewModel remote when !startRemote && remote.IsPullRequestActive => remote.PullRequests!,
                    _ => throw new InvalidOperationException("Handoff did not preserve the PR tab"),
                };
                after.SetForeground(true);
                await WorkspaceFixtures.WaitUntilAsync(() => after is { CanReveal: true, IsReading: false }, what: "PR after handoff");
                await Assert.That(after.Selected!.Subject.Number).IsEqualTo(1);
            } finally {
                var current = vm.CurrentWorkspace;
                vm.CloseWorkspace();
                if (current is not null) await current.TeardownAsync();
            }
        });
    }

    /// Pins that an unsent draft follows its session across lanes, and that the lane it left keeps
    /// no copy to resurrect on a later move back.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel("AvaloniaSession")]
    public async Task An_origin_handoff_carries_the_unsent_draft(bool startRemote) {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            var drafts = new ComposerDrafts();
            var service = new FakeDaemonClientService();
            var dto = WorkspaceFixtures.Agent("a1", "claude", hasTerminal: false, "/repos/kcap-cli", sessionId: "s1");
            service.Agents.AddOrUpdate(dto);
            var localRow = AgentRow.FromLocal(dto, new RepoIdentity("path:/repos/kcap-cli", "kcap-cli"));
            if (!startRemote) host.Directory.Rows.AddOrUpdate(localRow);
            var vm = NewVm(service,
                workspaceFactory: id => NewWorkspace(service, id, drafts: drafts),
                originOf: _ => startRemote ? AgentOrigin.Remote : AgentOrigin.Local,
                remoteWorkspaceFactory: id => host.New(id, "s1", drafts: drafts),
                trackWorkspaceTeardown: teardown => _ = teardown(), directory: host.Directory);
            try {
                vm.OpenSession("a1", startRemote ? AgentOrigin.Remote : AgentOrigin.Local);
                var before = vm.CurrentWorkspace!;
                static ChatTabViewModel? ChatOf(ISessionWorkspace? workspace) => workspace switch {
                    WorkspaceViewModel local => local.Chat,
                    RemoteSessionViewModel remote => remote.Chat,
                    _ => null,
                };
                await WorkspaceFixtures.WaitUntilAsync(() => ChatOf(before) is not null, what: "chat tab");
                ChatOf(before)!.ComposerText = "half a thought";

                if (startRemote) {
                    host.Directory.ProvenTwins.Add("a1");
                    host.Directory.Rows.AddOrUpdate(localRow);
                    host.Directory.Rows.Remove("remote:a1");
                } else {
                    host.Directory.Rows.AddOrUpdate(AgentRow.FromRemote(new AgentInstanceDto {
                        AgentId = "a1", SessionId = "s1", Status = "Running", DaemonName = "work-mac", OwnerUserId = "u1", Vendor = "claude",
                    }));
                    host.Directory.Rows.Remove("local:a1");
                }

                await WorkspaceFixtures.WaitUntilAsync(() => !ReferenceEquals(vm.CurrentWorkspace, before) && ChatOf(vm.CurrentWorkspace) is not null,
                    what: "rebound chat tab");
                await Assert.That(ChatOf(vm.CurrentWorkspace)!.ComposerText).IsEqualTo("half a thought");
                var left = startRemote ? AgentOrigin.Remote : AgentOrigin.Local;
                await Assert.That(drafts.Get(left, "a1")).IsEqualTo("");
            } finally {
                var current = vm.CurrentWorkspace;
                vm.CloseWorkspace();
                if (current is not null) await current.TeardownAsync();
            }
        });
    }

    /// Pins that a send the lane it went out on never confirmed comes back to the composer when the open session
    /// rebinds to its other lane, with the notice that says why, instead of leaving with the disposed tab.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel("AvaloniaSession")]
    public async Task An_origin_handoff_returns_an_unconfirmed_send_to_the_composer(bool startRemote) {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            using var tmp = new TempDir();
            host.Lane.StatusSubject.OnNext(new ServerLaneStatus(ServerLaneState.Connected, Subject: "u1", Epoch: 1));
            host.Detail = new(RemoteFixtures.Detail());
            var drafts = new ComposerDrafts();
            var ops = new ScriptedLocalControlOps();
            var time = new FakeTimeProvider();
            var service = new FakeDaemonClientService();
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["input/1"]));
            var transcript = tmp.CreateFile("t.jsonl", ["""{"type":"assistant","message":{"content":[{"type":"text","text":"Ready"}]}}"""]);
            var dto = WorkspaceFixtures.Agent("a1", "claude", hasTerminal: false, "/repos/kcap-cli", sessionId: "s1") with {
                TranscriptPath = transcript, TranscriptFormat = TranscriptFormats.Vendor,
            };
            service.Agents.AddOrUpdate(dto);
            var localRow = AgentRow.FromLocal(dto, new RepoIdentity("path:/repos/kcap-cli", "kcap-cli"));
            if (!startRemote) host.Directory.Rows.AddOrUpdate(localRow);
            var vm = NewVm(service,
                workspaceFactory: id => NewWorkspace(service, id, drafts: drafts, ops: ops, time: time),
                originOf: _ => startRemote ? AgentOrigin.Remote : AgentOrigin.Local,
                remoteWorkspaceFactory: id => host.New(id, "s1", drafts: drafts),
                trackWorkspaceTeardown: teardown => _ = teardown(), directory: host.Directory);
            static ChatTabViewModel? ChatOf(ISessionWorkspace? workspace) => workspace switch {
                WorkspaceViewModel local => local.Chat,
                RemoteSessionViewModel remote => remote.Chat,
                _ => null,
            };
            try {
                vm.OpenSession("a1", startRemote ? AgentOrigin.Remote : AgentOrigin.Local);
                var before = vm.CurrentWorkspace!;
                await WorkspaceFixtures.WaitUntilAsync(() => {
                    host.Time.Advance(ChatTabViewModel.PollInterval);
                    time.Advance(ChatTabViewModel.PollInterval);
                    // Only a remote feed's Reset seeds a chat; a local tail reads its file from the start with no Reset.
                    return ChatOf(before) is { } chat && (startRemote ? chat.HasSeed : chat.Phase == ChatTabPhase.Reading)
                        && chat.CanSendText;
                }, what: "a chat ready to send");
                if (!startRemote) ops.QueueSendText(new SendTextResult(true, null, null, null));
                ChatOf(before)!.ComposerText = "Reply with the word cobalt.";
                await ChatOf(before)!.SendCommand.Execute().ToTask();
                await Assert.That(ChatOf(before)!.QueuedMessages.Count).IsEqualTo(1);

                if (startRemote) {
                    host.Directory.ProvenTwins.Add("a1");
                    host.Directory.Rows.AddOrUpdate(localRow);
                    host.Directory.Rows.Remove("remote:a1");
                } else {
                    host.Directory.Rows.AddOrUpdate(AgentRow.FromRemote(new AgentInstanceDto {
                        AgentId = "a1", SessionId = "s1", Status = "Running", DaemonName = "work-mac", OwnerUserId = "u1", Vendor = "claude",
                    }));
                    host.Directory.Rows.Remove("local:a1");
                }

                await WorkspaceFixtures.WaitUntilAsync(() => !ReferenceEquals(vm.CurrentWorkspace, before) && ChatOf(vm.CurrentWorkspace) is not null,
                    what: "rebound chat tab");
                var after = ChatOf(vm.CurrentWorkspace)!;
                await WorkspaceFixtures.WaitUntilAsync(() => after.ComposerHint == QueuedChatMessage.ReturnedNote, what: "the returned-send notice");
                await Assert.That(after.ComposerText).IsEqualTo("Reply with the word cobalt.");
            } finally {
                var current = vm.CurrentWorkspace;
                vm.CloseWorkspace();
                if (current is not null) await current.TeardownAsync();
            }
        });
    }

    /// Pins that a send still in flight, its text still in the composer of a workspace not yet torn down, reaches the
    /// other lane's draft once: the composer's watcher hears the draft leave, so the send has to be taken first.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_workspace_handoff_returns_an_in_flight_send_once() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var tmp = new TempDir();
            var drafts = new ComposerDrafts();
            var ops = new ScriptedLocalControlOps();
            var time = new FakeTimeProvider();
            var service = new FakeDaemonClientService();
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["input/1"]));
            var transcript = tmp.CreateFile("t.jsonl", ["""{"type":"assistant","message":{"content":[{"type":"text","text":"Ready"}]}}"""]);
            service.Agents.AddOrUpdate(WorkspaceFixtures.Agent("a1", "claude", hasTerminal: false, "/repos/kcap-cli", sessionId: "s1") with {
                TranscriptPath = transcript, TranscriptFormat = TranscriptFormats.Vendor,
            });
            var workspace = NewWorkspace(service, "a1", drafts: drafts, ops: ops, time: time);
            try {
                await WorkspaceFixtures.WaitUntilAsync(() => {
                    time.Advance(ChatTabViewModel.PollInterval);
                    return workspace.Chat is { Phase: ChatTabPhase.Reading, CanSendText: true };
                }, what: "a chat ready to send");
                var chat = workspace.Chat!;
                var gate = ops.ArmSendText();
                chat.ComposerText = "Reply with the word cobalt.";
                var send = chat.SendCommand.Execute().ToTask();
                await WorkspaceFixtures.WaitUntilAsync(() => ops.SendTextCalls == 1, what: "the send in flight");

                workspace.HandDraftTo(AgentOrigin.Remote);

                await Assert.That(drafts.Get(AgentOrigin.Remote, "a1")).IsEqualTo("Reply with the word cobalt.");
                await Assert.That(drafts.Get(AgentOrigin.Local, "a1")).IsEqualTo("");
                gate.SetResult(new SendTextResult(true, null, null, null));
                await send;
            } finally {
                await workspace.TeardownAsync();
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Projections_follow_the_snapshot() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System);
            using var activation = vm.Activator.Activate();

            service.SnapshotsSubject.OnNext(Snap(daemon: "daemon-a", version: "1.2.3", serverUrl: "http://localhost:9999", connection: "connected"));
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));

            await Assert.That(vm.DaemonName).IsEqualTo("daemon-a");
            await Assert.That(vm.ServerUrl).IsEqualTo("http://localhost:9999");
            await Assert.That(vm.Alert).IsNull();
            await Assert.That(vm.ShowsConnected).IsTrue();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Restart_pending_raises_an_alert_while_connected() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var restartPending = new BehaviorSubject<DaemonRestartWait>(DaemonRestartWait.None);
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System, restartPending: restartPending);
            using var activation = vm.Activator.Activate();

            service.SnapshotsSubject.OnNext(Snap());
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            await Assert.That(vm.Alert).IsNull();

            restartPending.OnNext(DaemonRestartWait.Turns);

            await Assert.That(vm.Alert!.Text).IsEqualTo(MainWindowViewModel.RestartPendingText);
            await Assert.That(vm.Alert.Detail).IsEqualTo(MainWindowViewModel.RestartPendingMessage);

            restartPending.OnNext(DaemonRestartWait.None);

            await Assert.That(vm.Alert).IsNull();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Restart_pending_is_hidden_while_not_connected() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var restartPending = new BehaviorSubject<DaemonRestartWait>(DaemonRestartWait.Turns);
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System, restartPending: restartPending);
            using var activation = vm.Activator.Activate();

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));

            await Assert.That(vm.Alert!.Text).IsEqualTo(MainWindowViewModel.DaemonStoppedText);
        });
    }

    // ---- StripBuildMetadata (SEMVER only, everything from the first '+' is build metadata) ----

    [Test]
    [Arguments("1.2.3+abc", "1.2.3")]
    [Arguments("1.2.3", "1.2.3")]
    [Arguments("1.2.3+a.b+c", "1.2.3")] // only the FIRST '+' matters
    [Arguments("", "")]
    [Arguments(null, "")]
    public async Task StripBuildMetadata_keeps_the_semver(string? raw, string expected) {
        await Assert.That(MainWindowViewModel.StripBuildMetadata(raw)).IsEqualTo(expected);
    }

    /// A healthy stack shows nothing; every other state names what is wrong.
    [Test]
    [Arguments(AttachState.Connected, null, "connected", null)]
    [Arguments(AttachState.Connected, null, "", null)]
    [Arguments(AttachState.Connecting, null, "connected", MainWindowViewModel.DaemonConnectingText)]
    [Arguments(AttachState.Unreachable, "daemon_unreachable", "connected", MainWindowViewModel.DaemonStoppedText)]
    [Arguments(AttachState.Unreachable, "daemon_incompatible", "connected", MainWindowViewModel.DaemonMismatchText)]
    [Arguments(AttachState.Unreachable, ExpectedDaemonRestart.Reason, "connected", MainWindowViewModel.DaemonRestartingText)]
    [Arguments(AttachState.Unreachable, ExpectedDaemonRestart.StartingReason, "connected", MainWindowViewModel.DaemonStartingText)]
    [Arguments(AttachState.Unreachable, "socket_refused", "connected", MainWindowViewModel.DaemonUnreachableText)]
    [Arguments(AttachState.Connected, null, "connecting", MainWindowViewModel.ServerConnectingText)]
    [Arguments(AttachState.Connected, null, "reconnecting", MainWindowViewModel.ReconnectingText)]
    [Arguments(AttachState.Connected, null, "disconnected", MainWindowViewModel.ServerLostText)]
    public async Task AlertFor_is_silent_when_healthy_and_specific_otherwise(
            AttachState state, string? reason, string daemonConnection, string? text) {
        var alert = MainWindowViewModel.AlertFor(new AttachStatus(state, reason, null), daemonConnection);
        await Assert.That(alert?.Text).IsEqualTo(text);
    }

    /// Connected needs the attach and the daemon's hub both up, and gives way to any alert, so it
    /// cannot sit beside a word that says otherwise.
    [Test]
    [Arguments(AttachState.Connected, "connected", false, true)]
    [Arguments(AttachState.Connected, "connected", true, false)]
    [Arguments(AttachState.Connected, "", false, false)]
    [Arguments(AttachState.Connected, "reconnecting", false, false)]
    [Arguments(AttachState.Connecting, "connected", false, false)]
    [Arguments(AttachState.Unreachable, "connected", false, false)]
    public async Task ShowsConnectedFor_only_when_attached_connected_and_alert_free(
            AttachState state, string daemonConnection, bool alerting, bool expected) {
        var alert = alerting ? new RailAlert(MainWindowViewModel.RestartPendingText, StatusColors.InProgress) : null;
        await Assert.That(MainWindowViewModel.ShowsConnectedFor(new AttachStatus(state, null, null), daemonConnection, alert))
            .IsEqualTo(expected);
    }

    /// Launches go over the app's own lane, so the footer cannot say Connected while that lane is down,
    /// however healthy the daemon's hub is.
    [Test]
    [Arguments(ServerLaneState.Connecting, MainWindowViewModel.ServerConnectingText)]
    [Arguments(ServerLaneState.Retrying, MainWindowViewModel.ReconnectingText)]
    public async Task AlertFor_reports_the_apps_own_lane_while_the_daemon_is_connected(ServerLaneState lane, string text) {
        var connected = new AttachStatus(AttachState.Connected, null, null);
        var alert = MainWindowViewModel.AlertFor(connected, "connected", appLane: new ServerLaneStatus(lane, "socket closed"));

        await Assert.That(alert!.Text).IsEqualTo(text);
        await Assert.That(MainWindowViewModel.ShowsConnectedFor(connected, "connected", alert)).IsFalse();
    }

    [Test]
    public async Task AlertFor_carries_the_lanes_failure_as_its_detail() {
        var alert = MainWindowViewModel.AlertFor(new AttachStatus(AttachState.Connected, null, null), "connected",
            appLane: new ServerLaneStatus(ServerLaneState.Retrying, "socket closed"));
        await Assert.That(alert!.Detail).IsEqualTo("socket closed");
    }

    /// A daemon left behind by an update is the actionable diagnosis, so the app lane's word gives way to it.
    [Test]
    public async Task AlertFor_keeps_a_daemon_left_behind_ahead_of_the_apps_lane() {
        var copy = new DaemonOnOtherInstall("1.0.0", "/old/kcap", CopyFailure: "denied");
        var alert = MainWindowViewModel.AlertFor(new AttachStatus(AttachState.Connected, null, null), "connected",
            otherInstall: copy, appLane: new ServerLaneStatus(ServerLaneState.Retrying));
        await Assert.That(alert!.Text).IsEqualTo(MainWindowViewModel.DaemonNotUpdatedText);
    }

    /// Waiting on the daemon hub will not restore an expired sign-in, so it wins whatever the attach says.
    [Test]
    [Arguments(AttachState.Connected, null, "reconnecting")]
    [Arguments(AttachState.Connected, null, "connected")]
    [Arguments(AttachState.Connecting, null, "connected")]
    [Arguments(AttachState.Unreachable, "daemon_unreachable", "connected")]
    public async Task AlertFor_sign_in_required_wins_over_attach_and_daemon_connection(
            AttachState state, string? reason, string daemonConnection) {
        var alert = MainWindowViewModel.AlertFor(new AttachStatus(state, reason, null), daemonConnection, signedOut: true);
        await Assert.That(alert!.Text).IsEqualTo(MainWindowViewModel.SignInRequiredText);
    }

    /// The move to the Windows service brings the daemon back itself, so it reads as a restart, not a stop.
    [Test]
    public async Task AlertFor_reads_as_restarting_while_the_daemon_moves_to_the_windows_service() {
        var alert = MainWindowViewModel.AlertFor(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null), "",
            moving: true);
        await Assert.That(alert!.Text).IsEqualTo(MainWindowViewModel.DaemonRestartingText);
    }

    /// A stopped local server explains a daemon that cannot reach it, so it outranks the daemon's
    /// reconnecting word; a daemon that is itself down outranks both.
    [Test]
    public async Task AlertFor_puts_the_local_server_between_the_attach_and_the_daemon_connection() {
        var local = MainWindowViewModel.LocalServerAlertFor(updateFailed: false, starting: false, stopped: true);
        var connected = new AttachStatus(AttachState.Connected, null, null);

        await Assert.That(MainWindowViewModel.AlertFor(connected, "reconnecting", local: local)).IsEqualTo(local);
        await Assert.That(MainWindowViewModel.AlertFor(
                new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null), "reconnecting", local: local)!.Text)
            .IsEqualTo(MainWindowViewModel.DaemonStoppedText);
    }

    [Test]
    [Arguments(false, false, false, null, null)]
    [Arguments(false, false, true, MainWindowViewModel.LocalStoppedText, StatusColors.InProgress)]
    [Arguments(false, true, true, MainWindowViewModel.LocalStartingText, StatusColors.Pending)]
    [Arguments(true, false, true, MainWindowViewModel.LocalUpdateFailedText, StatusColors.Disrupted)]
    public async Task LocalServerAlertFor_names_a_stopped_server(
            bool updateFailed, bool starting, bool stopped, string? text, string? tone) {
        var alert = MainWindowViewModel.LocalServerAlertFor(updateFailed, starting, stopped);
        await Assert.That(alert?.Text).IsEqualTo(text);
        await Assert.That(alert?.Tone).IsEqualTo(tone);
    }

    /// A stopped server whose installation is gone, is being changed by another kcap, or whose port another program
    /// holds says so, and its hover says why. Only an installation missing its server's files is red: it
    /// cannot run until it is reinstalled.
    [Test]
    [Arguments(LocalServerCondition.Changing, MainWindowViewModel.LocalChangingText, StatusColors.Pending)]
    [Arguments(LocalServerCondition.Uninstalled, MainWindowViewModel.LocalRemovedText, StatusColors.InProgress)]
    [Arguments(LocalServerCondition.Purged, MainWindowViewModel.LocalRemovedText, StatusColors.InProgress)]
    [Arguments(LocalServerCondition.NotInstalled, MainWindowViewModel.LocalRemovedText, StatusColors.InProgress)]
    [Arguments(LocalServerCondition.FilesMissing, MainWindowViewModel.LocalNeedsAttentionText, StatusColors.Disrupted)]
    [Arguments(LocalServerCondition.Interrupted, MainWindowViewModel.LocalNeedsAttentionText, StatusColors.InProgress)]
    [Arguments(LocalServerCondition.Unreadable, MainWindowViewModel.LocalNeedsAttentionText, StatusColors.InProgress)]
    [Arguments(LocalServerCondition.PortTaken, MainWindowViewModel.LocalPortTakenText, StatusColors.InProgress)]
    [Arguments(LocalServerCondition.Restarting, MainWindowViewModel.LocalRestartingText, StatusColors.Pending)]
    public async Task LocalServerAlertFor_names_a_gone_or_changing_installation(
            LocalServerCondition condition, string text, string tone) {
        var alert = MainWindowViewModel.LocalServerAlertFor(updateFailed: false, starting: false, stopped: true, condition);

        await Assert.That(alert!.Text).IsEqualTo(text);
        await Assert.That(alert.Tone).IsEqualTo(tone);
        await Assert.That(alert.Detail).IsEqualTo(condition.Explanation);
    }

    /// The lowest rung: a queued daemon restart, with its long copy on hover.
    [Test]
    public async Task AlertFor_restart_pending_only_when_nothing_else_is_wrong() {
        var connected = new AttachStatus(AttachState.Connected, null, null);

        var pending = MainWindowViewModel.AlertFor(connected, "connected", restartPending: DaemonRestartWait.Turns);
        await Assert.That(pending!.Text).IsEqualTo(MainWindowViewModel.RestartPendingText);
        await Assert.That(pending.Detail).IsEqualTo(MainWindowViewModel.RestartPendingMessage);

        await Assert.That(MainWindowViewModel.AlertFor(connected, "reconnecting", restartPending: DaemonRestartWait.Turns)!.Text)
            .IsEqualTo(MainWindowViewModel.ReconnectingText);
    }

    /// A when-idle restart has no turn wait to promise: idle agents hold it for as long as they stay. A marker that does
    /// not say what it waits for promises neither.
    [Test]
    [Arguments(DaemonRestartWait.Agents, MainWindowViewModel.RestartWhenNoAgentsMessage)]
    [Arguments(DaemonRestartWait.Unstated, MainWindowViewModel.RestartUnstatedMessage)]
    public async Task AlertFor_a_restart_not_waiting_for_turns_says_what_it_waits_for(DaemonRestartWait wait, string message) {
        var connected = new AttachStatus(AttachState.Connected, null, null);

        var pending = MainWindowViewModel.AlertFor(connected, "connected", restartPending: wait);

        await Assert.That(pending!.Text).IsEqualTo(MainWindowViewModel.RestartPendingText);
        await Assert.That(pending.Detail).IsEqualTo(message);
    }

    /// A signed-out daemon on another server cannot be repaired by the app's Sign in, so the
    /// mismatch speaks instead of its sign-out and no Sign in is offered, even on the app's profile.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_signed_out_daemon_on_another_server_alerts_the_mismatch() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                tenantName: "kurrent", appServerUrl: "https://kurrent.kcap.ai", requestSignIn: () => { });
            using var activation = vm.Activator.Activate();

            service.SnapshotsSubject.OnNext(Snap(serverUrl: "https://other.kcap.ai", connection: "disconnected",
                credential: "env", profile: "kurrent"));
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));

            await Assert.That(vm.Alert?.Text).IsEqualTo(MainWindowViewModel.DaemonOtherServerText);
            await Assert.That(vm.SignInVisible).IsFalse();
        });
    }

    /// A daemon on another server outranks the reports that assume it serves this app, and gives way
    /// to a local server that needs the user.
    [Test]
    public async Task AlertFor_a_daemon_on_another_server_outranks_its_hub_word_and_queued_restarts() {
        var connected = new AttachStatus(AttachState.Connected, null, null);
        const string notice = "This machine's daemon uses another server.";

        var alert = MainWindowViewModel.AlertFor(connected, "reconnecting", restartPending: DaemonRestartWait.Turns,
            otherServerNotice: notice);
        await Assert.That(alert!.Text).IsEqualTo(MainWindowViewModel.DaemonOtherServerText);
        await Assert.That(alert.Detail).IsEqualTo(notice);

        var local = MainWindowViewModel.LocalServerAlertFor(updateFailed: false, starting: false, stopped: true);
        await Assert.That(MainWindowViewModel.AlertFor(connected, "connected", local: local, otherServerNotice: notice))
            .IsEqualTo(local);
    }

    /// A restart waiting for turns follows an update to the other install, so it outranks the report; any other queued
    /// restart brings back the same version, so the report outranks it.
    [Test]
    [Arguments(DaemonRestartWait.None, MainWindowViewModel.DaemonNotUpdatedText)]
    [Arguments(DaemonRestartWait.Agents, MainWindowViewModel.DaemonNotUpdatedText)]
    [Arguments(DaemonRestartWait.Unstated, MainWindowViewModel.DaemonNotUpdatedText)]
    [Arguments(DaemonRestartWait.Turns, MainWindowViewModel.RestartPendingText)]
    public async Task AlertFor_a_daemon_on_another_install_is_outranked_only_by_a_turn_wait(DaemonRestartWait wait, string text) {
        var connected = new AttachStatus(AttachState.Connected, null, null);
        var other = new DaemonOnOtherInstall("1.4.1-beta.2+d12e8ca", "/opt/homebrew/lib/node_modules/@kurrent/kcap/bin/kcap-daemon");

        var alert = MainWindowViewModel.AlertFor(connected, "connected", otherInstall: other, restartPending: wait);

        await Assert.That(alert!.Text).IsEqualTo(text);
        if (text == MainWindowViewModel.DaemonNotUpdatedText)
            await Assert.That(alert.Detail).Contains("kcap 1.4.1-beta.2 from /opt/homebrew/lib/node_modules/@kurrent/kcap/bin/kcap-daemon");
    }

    /// kcap update does not touch the app's own copy of its CLI, so the alert names why the app could not replace it.
    /// No queued restart outranks it: each one starts that same copy again.
    [Test]
    [Arguments(DaemonRestartWait.None)]
    [Arguments(DaemonRestartWait.Turns)]
    [Arguments(DaemonRestartWait.Agents)]
    public async Task AlertFor_a_daemon_on_a_cli_copy_the_app_could_not_replace_names_the_failure(DaemonRestartWait wait) {
        var connected = new AttachStatus(AttachState.Connected, null, null);
        var copy = new DaemonOnOtherInstall("1.4.0", "/home/u/.local/share/kcap/desktop/bin/kcap-daemon", "No space left on device.");

        var alert = MainWindowViewModel.AlertFor(connected, "connected", otherInstall: copy, restartPending: wait);

        await Assert.That(alert!.Text).IsEqualTo(MainWindowViewModel.DaemonNotUpdatedText);
        await Assert.That(alert.Detail).Contains("kcap 1.4.0 from /home/u/.local/share/kcap/desktop/bin/kcap-daemon");
        await Assert.That(alert.Detail).Contains("No space left on device. Fix that");
        await Assert.That(alert.Detail).DoesNotContain("kcap update");
    }

    [Test]
    [Arguments(null, "")]
    [Arguments("", "")]
    [Arguments("   ", "")]
    [Arguments("default", "")]
    [Arguments("Default", "")]
    [Arguments("kurrent", "kurrent")]
    public async Task ProfileLabelForRail_hides_the_built_in_default(string? profile, string expected) {
        await Assert.That(MainWindowViewModel.ProfileLabelForRail(profile)).IsEqualTo(expected);
    }

    /// A daemon attached to another server must not lend its host to the app's org, and its hub
    /// being up says nothing about this app's server: the footer alerts instead of saying Connected.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_daemon_on_another_server_alerts_and_keeps_the_app_profiles_identity() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                tenantName: "kurrent", appServerUrl: "https://kurrent.kcap.ai");
            using var activation = vm.Activator.Activate();

            service.SnapshotsSubject.OnNext(Snap(serverUrl: "https://other.kcap.ai", connection: "connected"));
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));

            await Assert.That(vm.FooterIdentity).IsEqualTo("kurrent · kurrent.kcap.ai");
            await Assert.That(vm.FooterServerUrl).IsEqualTo("https://kurrent.kcap.ai");
            await Assert.That(vm.Alert?.Text).IsEqualTo(MainWindowViewModel.DaemonOtherServerText);
            await Assert.That(vm.Alert?.Detail).Contains("another server");
            await Assert.That(vm.ShowsConnected).IsFalse();

            service.SnapshotsSubject.OnNext(Snap(serverUrl: "https://kurrent.kcap.ai", connection: "connected"));

            await Assert.That(vm.Alert).IsNull();
            await Assert.That(vm.ShowsConnected).IsTrue();
        });
    }

    /// The footer names the host, port included, never the scheme; either half stands alone when
    /// the other is missing.
    [Test]
    [Arguments("kurrent", "https://kurrent.kcap.ai", "kurrent · kurrent.kcap.ai")]
    [Arguments("kurrent", "http://localhost:9999", "kurrent · localhost:9999")]
    [Arguments("", "https://kurrent.kcap.ai", "kurrent.kcap.ai")]
    [Arguments("kurrent", "", "kurrent")]
    [Arguments("kurrent", "not a url", "kurrent")]
    [Arguments("", "", "")]
    public async Task IdentityLine_joins_the_org_and_the_server_host(string tenant, string serverUrl, string expected) {
        await Assert.That(MainWindowViewModel.IdentityLine(tenant, serverUrl)).IsEqualTo(expected);
    }

    /// The alert takes the launcher card's tone: grey while in progress, amber when it needs the user, red once broken.
    [Test]
    [Arguments(AttachState.Connecting, null, "connected", false, StatusColors.Pending)]
    [Arguments(AttachState.Unreachable, "daemon_restarting", "connected", false, StatusColors.Pending)]
    [Arguments(AttachState.Unreachable, "daemon_unreachable", "connected", false, StatusColors.InProgress)]
    [Arguments(AttachState.Unreachable, "daemon_unreachable", "connected", true, StatusColors.Disrupted)]
    [Arguments(AttachState.Unreachable, "daemon_incompatible", "connected", false, StatusColors.Disrupted)]
    [Arguments(AttachState.Connected, null, "connecting", false, StatusColors.Pending)]
    [Arguments(AttachState.Connected, null, "reconnecting", false, StatusColors.Pending)]
    [Arguments(AttachState.Connected, null, "disconnected", false, StatusColors.InProgress)]
    public async Task AlertFor_matches_the_launcher_card_tone(
            AttachState state, string? reason, string daemonConnection, bool failed, string expectedTone) {
        var alert = MainWindowViewModel.AlertFor(new AttachStatus(state, reason, null), daemonConnection, failed: failed);
        await Assert.That(alert!.Tone).IsEqualTo(expectedTone);
    }

    /// An expired sign-in needs the user; only a local server that refused the app, which the card reports as a failure, is red.
    [Test]
    [Arguments(false, StatusColors.InProgress)]
    [Arguments(true, StatusColors.Disrupted)]
    public async Task AlertFor_signed_out_follows_the_card(bool failed, string expectedTone) {
        var status = new AttachStatus(AttachState.Connected, null, null);
        var alert = MainWindowViewModel.AlertFor(status, "reconnecting", signedOut: true, failed: failed);
        await Assert.That(alert!.Tone).IsEqualTo(expectedTone);
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Daemon_sign_in_updates_survive_launcher_disposal() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            const string server = "https://app.example";
            var service = new FakeDaemonClientService();
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            var home = new HomeViewModel(service, new AppStateStore(path), new UnusedLaunchClient(),
                () => Task.FromResult(Array.Empty<string>()), TimeProvider.System, appServerUrl: server);
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                tenantName: "work", home: home, appServerUrl: server, requestSignIn: () => { });
            using var activation = vm.Activator.Activate();
            using (home) {
                service.SnapshotsSubject.OnNext(Snap(connection: "reconnecting", credential: "signed_out", profile: "work", serverUrl: server));
                await Assert.That(home.SignInVisible).IsTrue();
            }

            await Assert.That(() => service.SnapshotsSubject.OnNext(Snap(connection: "connected", profile: "work", serverUrl: server))).ThrowsNothing();
            await Assert.That(vm.SignInVisible).IsFalse();
            await Assert.That(() => service.SnapshotsSubject.OnNext(Snap(connection: "reconnecting", credential: "signed_out", profile: "work", serverUrl: server))).ThrowsNothing();
            await Assert.That(vm.SignInVisible).IsTrue();
        });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel("AvaloniaSession")]
    public async Task A_local_daemon_failure_stays_red_when_a_healthy_remote_machine_is_selected(bool remoteFirst) {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            var service = new FakeDaemonClientService();
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
            var remote = new FakeRemoteAgents();
            remote.DaemonsSubject.OnNext([
                new DaemonInfo { Name = "home-pc", OwnerUserId = "u1", Connected = true },
            ]);
            var lane = new FakeServerLane();
            lane.StatusSubject.OnNext(new ServerLaneStatus(ServerLaneState.Connected));
            using var home = new HomeViewModel(service, new AppStateStore(path), new UnusedLaunchClient(),
                () => Task.FromResult(Array.Empty<string>()), TimeProvider.System, daemons: remote.Daemons,
                viewerId: _ => Task.FromResult<string?>("u1"), laneStatus: lane.Status);
            using var report = new BehaviorSubject<string?>(null);
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                home: home, laneStatus: lane.Status, lifecycleAttention: report);
            using var activation = vm.Activator.Activate();
            const string failed = "The daemon didn't start. Press Start daemon to try again.";
            if (!remoteFirst) {
                report.OnNext(failed);
                await Assert.That(vm.Alert!.Tone).IsEqualTo(StatusColors.Disrupted);
            }
            await home.SelectMachineAsync("home-pc", isLocal: false);
            if (remoteFirst) report.OnNext(failed);

            await Assert.That(home.BannerFailed).IsFalse();
            await Assert.That(vm.Alert!.Text).IsEqualTo(MainWindowViewModel.DaemonStoppedText);
            await Assert.That(vm.Alert!.Tone).IsEqualTo(StatusColors.Disrupted);

            report.OnNext(null);
            await Assert.That(vm.Alert!.Tone).IsEqualTo(StatusColors.InProgress);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Sign_in_required_wins_over_daemon_reconnecting() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            var service = new FakeDaemonClientService();
            var lane = new FakeServerLane();
            using var home = new HomeViewModel(
                service, new AppStateStore(path), new UnusedLaunchClient(),
                () => Task.FromResult(Array.Empty<string>()), TimeProvider.System, laneStatus: lane.Status);
            var vm = new MainWindowViewModel(
                service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                home: home, laneStatus: lane.Status);
            using var activation = vm.Activator.Activate();

            service.SnapshotsSubject.OnNext(Snap(connection: "reconnecting"));
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            await Assert.That(vm.Alert!.Text).IsEqualTo(MainWindowViewModel.ReconnectingText);
            await Assert.That(vm.Alert!.Tone).IsEqualTo(StatusColors.Pending);

            lane.StatusSubject.OnNext(new ServerLaneStatus(ServerLaneState.SignedOut));
            await Assert.That(home.ConnectionNotice).IsEqualTo(HomeViewModel.SignInExpiredNotice);
            await Assert.That(vm.Alert!.Text).IsEqualTo(MainWindowViewModel.SignInRequiredText);
            // An expired sign-in needs the user, which is how the launcher's card shows it too.
            await Assert.That(vm.Alert!.Tone).IsEqualTo(StatusColors.InProgress);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task SignInVisible_tracks_signed_out_only_when_a_sign_in_action_exists() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var lane = new FakeServerLane();
            var without = new MainWindowViewModel(
                service, CancellationToken.None, TestActivity.New(), TimeProvider.System, laneStatus: lane.Status);
            var with = new MainWindowViewModel(
                service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                laneStatus: lane.Status, requestSignIn: () => { });
            using var a = without.Activator.Activate();
            using var b = with.Activator.Activate();

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            lane.StatusSubject.OnNext(new ServerLaneStatus(ServerLaneState.SignedOut));
            await Assert.That(without.SignInVisible).IsFalse();
            await Assert.That(with.SignInVisible).IsTrue();

            lane.StatusSubject.OnNext(new ServerLaneStatus(ServerLaneState.Connected));
            await Assert.That(with.SignInVisible).IsFalse();
        });
    }

    /// An empty rail reads as loading, never "No sessions", until the daemon has attached and the server
    /// lane has finished its first listing read; a lane with nothing coming holds nothing back.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_empty_rail_is_loading_until_both_lanes_have_listed() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var lane = new FakeServerLane();
            using var sessions = new FakeServerSessionsService();
            sessions.AnsweredSubject.OnNext(false);
            using var directory = new FakeAgentDirectory();
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                rail: rail, laneStatus: lane.Status, sessions: sessions);
            using var _ = vm.Activator.Activate();

            await Assert.That(vm.LoadingSessions).IsTrue();
            await Assert.That(vm.ShowsNoSessions).IsFalse();

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            lane.StatusSubject.OnNext(new ServerLaneStatus(ServerLaneState.Connecting));
            await Assert.That(vm.LoadingSessions).IsTrue();
            await Assert.That(vm.ShowsNoSessions).IsFalse();

            lane.StatusSubject.OnNext(new ServerLaneStatus(ServerLaneState.Connected));
            await Assert.That(vm.LoadingSessions).IsTrue();
            await Assert.That(vm.ShowsNoSessions).IsFalse();

            sessions.AnsweredSubject.OnNext(true);
            await Assert.That(vm.LoadingSessions).IsFalse();
            await Assert.That(vm.ShowsNoSessions).IsTrue();

            sessions.AnsweredSubject.OnNext(false);
            lane.StatusSubject.OnNext(new ServerLaneStatus(ServerLaneState.SignedOut));
            await Assert.That(vm.LoadingSessions).IsFalse();
            await Assert.That(vm.ShowsNoSessions).IsTrue();
        });
    }

    /// Rows already showing are the answer: the rail shows them, not a loading state, while a lane catches up.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_rail_with_rows_is_not_loading_while_a_lane_catches_up() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var lane = new FakeServerLane();
            using var sessions = new FakeServerSessionsService();
            sessions.AnsweredSubject.OnNext(false);
            using var directory = new FakeAgentDirectory();
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                rail: rail, laneStatus: lane.Status, sessions: sessions);
            using var _ = vm.Activator.Activate();
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            lane.StatusSubject.OnNext(new ServerLaneStatus(ServerLaneState.Connected));

            directory.Rows.AddOrUpdate(RemoteHost.ServerRow("s1"));

            await Assert.That(vm.LoadingSessions).IsFalse();
            await Assert.That(vm.ShowsNoSessions).IsFalse();
        });
    }

    /// The local server's state reaches the rail only through the alert, and only while it needs the user.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_stopped_local_server_is_an_alert() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            var service = new FakeDaemonClientService();
            var lane = new FakeServerLane();
            using var home = new HomeViewModel(service, new AppStateStore(path), new UnusedLaunchClient(),
                () => Task.FromResult(Array.Empty<string>()), TimeProvider.System, laneStatus: lane.Status);
            using var recovery = new LocalServerRecoveryViewModel(lane.Status, isLocalServer: true,
                _ => Task.FromResult(new ProcessResult(0, "", "", false)), () => Task.CompletedTask, CancellationToken.None);
            home.AttachLocalServerRecovery(recovery);
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                home: home, laneStatus: lane.Status);
            using var activation = vm.Activator.Activate();
            service.SnapshotsSubject.OnNext(Snap(connection: "connected"));
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            lane.StatusSubject.OnNext(new ServerLaneStatus(ServerLaneState.Connected));
            await Assert.That(vm.Alert).IsNull();

            lane.StatusSubject.OnNext(new ServerLaneStatus(ServerLaneState.Retrying));
            await Assert.That(vm.Alert!.Text).IsEqualTo(MainWindowViewModel.LocalStoppedText);

            lane.StatusSubject.OnNext(new ServerLaneStatus(ServerLaneState.Connected));
            await Assert.That(vm.Alert).IsNull();
        });
    }

    // ---- Start/Reconnect visibility (one primary action: Start when unreachable-down;
    // Reconnect when connecting or skew — never both) ----

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Start_and_reconnect_visibility_are_mutually_exclusive() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var (_, home, tmp) = WithLauncher(service);
            using var _tmp = tmp;
            using var _home = home;

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connecting, null, null));
            await Assert.That(home.DaemonStartVisible).IsFalse();
            await Assert.That(home.DaemonRetryVisible).IsTrue();

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            await Assert.That(home.DaemonStartVisible).IsFalse();
            await Assert.That(home.DaemonRetryVisible).IsFalse();

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
            await Assert.That(home.DaemonStartVisible).IsTrue();
            await Assert.That(home.DaemonRetryVisible).IsFalse();

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_incompatible", null));
            await Assert.That(home.DaemonStartVisible).IsFalse();
            await Assert.That(home.DaemonRetryVisible).IsTrue();
        });
    }

    /// The move to the Windows service takes the daemon down and brings it back itself, so Start is not offered
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Start_is_not_offered_while_the_daemon_moves_to_the_windows_service() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var moving = new BehaviorSubject<bool>(true);
            var (_, home, tmp) = WithLauncher(service, moving);
            using var _tmp = tmp;
            using var _home = home;

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
            await Assert.That(home.DaemonStartVisible).IsFalse();

            moving.OnNext(false);
            await Assert.That(home.DaemonStartVisible).IsTrue();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_start_button_stays_visible_while_a_start_is_in_flight_unlike_CanExecute() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var (vm, home, tmp) = WithLauncher(service);
            using var _tmp = tmp;
            using var _home = home;

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));

            var startCanExecute = false;
            using var subStart = vm.StartDaemonCommand.CanExecute.Subscribe(v => startCanExecute = v);

            var gate = new TaskCompletionSource();
            service.StartBehavior = async _ => {
                await gate.Task;
                return new StartDaemonResult(true, null);
            };

            var execute = vm.StartDaemonCommand.Execute().ToTask();
            await Assert.That(startCanExecute).IsFalse(); // command disabled while in flight...
            await Assert.That(home.DaemonStartVisible).IsTrue();  // ...but the button itself stays visible

            gate.SetResult();
            await execute;
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Command_enablement_matrix() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System);

            var startCanExecute = false;
            var retryCanExecute = false;
            using var subStart = vm.StartDaemonCommand.CanExecute.Subscribe(v => startCanExecute = v);
            using var subRetry = vm.RetryCommand.CanExecute.Subscribe(v => retryCanExecute = v);

            foreach (var reason in new[] { "daemon_unreachable", "daemon_incompatible" }) {
                service.StatusSubject.OnNext(new AttachStatus(AttachState.Connecting, null, null));
                await Assert.That(startCanExecute).IsFalse();
                await Assert.That(retryCanExecute).IsTrue();

                service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
                await Assert.That(startCanExecute).IsFalse();
                await Assert.That(retryCanExecute).IsFalse();

                service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, reason, null));
                await Assert.That(startCanExecute).IsEqualTo(reason == "daemon_unreachable");
                await Assert.That(retryCanExecute).IsEqualTo(reason != "daemon_unreachable");
            }

            // In-flight: an outstanding start disables StartDaemonCommand even though the
            // status itself keeps satisfying (Unreachable, daemon_unreachable) throughout —
            // ReactiveCommand's own CanExecute ANDs in "not currently executing".
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
            await Assert.That(startCanExecute).IsTrue();

            var gate = new TaskCompletionSource();
            service.StartBehavior = async _ => {
                await gate.Task;
                return new StartDaemonResult(true, null);
            };

            var execute = vm.StartDaemonCommand.Execute().ToTask();
            await Assert.That(startCanExecute).IsFalse(); // in flight

            gate.SetResult();
            await execute;
            await Assert.That(startCanExecute).IsTrue(); // status unchanged, attempt finished
        });
    }

    /// A daemon whose process is up but not yet serving is coming back by itself: neither a Start
    /// (which would race it) nor a Reconnect (which the attach already retries) is the next step.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_starting_daemon_offers_neither_start_nor_reconnect() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System);
            var startCanExecute = true;
            var retryCanExecute = true;
            using var subStart = vm.StartDaemonCommand.CanExecute.Subscribe(v => startCanExecute = v);
            using var subRetry = vm.RetryCommand.CanExecute.Subscribe(v => retryCanExecute = v);

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, ExpectedDaemonRestart.StartingReason, null));

            await Assert.That(startCanExecute).IsFalse();
            await Assert.That(retryCanExecute).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Incompatible_renders_neutral_skew_message() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var (vm, home, tmp) = WithLauncher(service);
            using var _tmp = tmp;
            using var _home = home;
            using var activation = vm.Activator.Activate();

            var startCanExecute = false;
            var retryCanExecute = false;
            using var subStart = vm.StartDaemonCommand.CanExecute.Subscribe(v => startCanExecute = v);
            using var subRetry = vm.RetryCommand.CanExecute.Subscribe(v => retryCanExecute = v);

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_incompatible", null));

            await Assert.That(vm.Reason).IsNotNull();
            await Assert.That(vm.Reason).IsEqualTo(HomeViewModel.DaemonIncompatibleNotice);
            await Assert.That(vm.Reason!).DoesNotContain("daemon_incompatible");
            await Assert.That(home.DaemonStartVisible).IsFalse();
            await Assert.That(home.DaemonRetryVisible).IsTrue();
            await Assert.That(startCanExecute).IsFalse();
            await Assert.That(retryCanExecute).IsTrue();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Start_message_lifecycle() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System);
            using var activation = vm.Activator.Activate();

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
            await Assert.That(vm.Reason).IsEqualTo(HomeViewModel.DaemonDownNotice);
            await Assert.That(vm.Reason!).DoesNotContain("daemon_unreachable");

            service.StartBehavior = _ => Task.FromResult(new StartDaemonResult(false, "boom: could not bind socket"));
            await vm.StartDaemonCommand.Execute().ToTask();
            await Assert.That(vm.StartMessage).IsEqualTo("boom: could not bind socket");

            // StartingMessage is set before the gated startAction returns.
            var gate = new TaskCompletionSource();
            service.StartBehavior = async _ => {
                await gate.Task;
                return new StartDaemonResult(true, null);
            };
            var execute = vm.StartDaemonCommand.Execute().ToTask();
            await Assert.That(vm.StartMessage).IsEqualTo(MainWindowViewModel.StartingMessage);
            gate.SetResult();
            await execute;
            await Assert.That(vm.StartMessage).IsEqualTo("Starting the daemon. Waiting for it to connect…");

            // A transition to Connected clears it too.
            service.StartBehavior = _ => Task.FromResult(new StartDaemonResult(false, "second failure"));
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
            await vm.StartDaemonCommand.Execute().ToTask();
            await Assert.That(vm.StartMessage).IsEqualTo("second failure");

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            await Assert.That(vm.StartMessage).IsNull();
        });
    }

    // ILifecycleSurface.Status one-liners ride the same StartMessage lane.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Lifecycle_status_sets_and_is_cleared_like_a_start_failure() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var lifecycleStatus = new Subject<string?>();
            var vm = new MainWindowViewModel(
                service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                lifecycleStatus: lifecycleStatus);
            using var activation = vm.Activator.Activate();

            lifecycleStatus.OnNext("daemon started, app not yet attached — retrying");
            await Assert.That(vm.StartMessage).IsEqualTo("daemon started, app not yet attached — retrying");

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            await Assert.That(vm.StartMessage).IsNull(); // same Connected-transition clear RunStartAsync's own message gets
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Reconnect_sets_reconnecting_then_settles_if_still_unreachable() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var (vm, home, tmp) = WithLauncher(service);
            using var _tmp = tmp;
            using var _home = home;
            using var activation = vm.Activator.Activate();

            // Reconnect is offered while connecting or skewed — not while Start owns the down case.
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connecting, null, null));
            await Assert.That(vm.StartMessage).IsNull();
            await Assert.That(home.DaemonRetryVisible).IsTrue();

            var execute = vm.RetryCommand.Execute().ToTask();
            await Assert.That(vm.StartMessage).IsEqualTo(MainWindowViewModel.ReconnectingMessage);
            await execute;

            // Still unreachable after the reattach kick: replace the in-flight copy.
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connecting, null, null));
            await Assert.That(vm.StartMessage).IsEqualTo(MainWindowViewModel.ReconnectingMessage);

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
            await Assert.That(vm.StartMessage).IsEqualTo(MainWindowViewModel.ReconnectFailedMessage);

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            await Assert.That(vm.StartMessage).IsNull();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Already_running_reconnect_status_clears_when_attach_stays_unreachable() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var lifecycleStatus = new Subject<string?>();
            var vm = new MainWindowViewModel(
                service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                lifecycleStatus: lifecycleStatus);
            using var activation = vm.Activator.Activate();

            lifecycleStatus.OnNext(DaemonLifecycleController.AlreadyRunningReconnectStatus);
            await Assert.That(vm.StartMessage).IsEqualTo(DaemonLifecycleController.AlreadyRunningReconnectStatus);

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
            await Assert.That(vm.StartMessage).IsEqualTo(MainWindowViewModel.ReconnectFailedMessage);
        });
    }

    /// A connected daemon never clears the banner, so a withdrawn line has to; a line another
    /// sender set since stays.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_withdrawn_lifecycle_line_clears_only_while_it_is_still_shown() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var lifecycleStatus = new Subject<string?>();
            var lifecycleAttention = new Subject<string?>();
            var vm = new MainWindowViewModel(
                service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                lifecycleStatus: lifecycleStatus, lifecycleAttention: lifecycleAttention);
            using var activation = vm.Activator.Activate();
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));

            lifecycleStatus.OnNext("Installing the command-line tool was canceled.");
            lifecycleStatus.OnNext(null);
            var withdrawn = vm.StartMessage;

            lifecycleStatus.OnNext("Installing the command-line tool was canceled.");
            lifecycleAttention.OnNext("The daemon didn't come up cleanly.");
            lifecycleStatus.OnNext(null);
            var replaced = vm.StartMessage;

            lifecycleStatus.OnNext("Installing the command-line tool failed.");
            lifecycleAttention.OnNext(null);
            var restored = vm.StartMessage;

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            lifecycleAttention.OnNext("The daemon didn't come up cleanly.");
            lifecycleAttention.OnNext(null);

            await Assert.That(withdrawn).IsNull();
            await Assert.That(replaced).IsEqualTo("The daemon didn't come up cleanly.");
            await Assert.That(restored).IsEqualTo("Installing the command-line tool failed.");
            await Assert.That(vm.StartMessage).IsNull(); // a connect cleared the status line, so nothing comes back
        });
    }

    /// A withdrawal falls back to the newest standing line: an identity report outranks a lane line posted before it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_withdrawal_after_an_identity_report_restores_the_report() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var lifecycleStatus = new Subject<string?>();
            var lifecycleAttention = new Subject<string?>();
            var identity = new Subject<string?>();
            var vm = new MainWindowViewModel(
                service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                lifecycleStatus: lifecycleStatus, lifecycleAttention: lifecycleAttention, identityReport: identity);
            using var activation = vm.Activator.Activate();
            const string report = "Daemon daemon-a is running for another server.";

            lifecycleStatus.OnNext("Installing the command-line tool failed.");
            identity.OnNext(report);
            lifecycleAttention.OnNext("The daemon didn't come up cleanly.");
            lifecycleAttention.OnNext(null);

            await Assert.That(vm.StartMessage).IsEqualTo(report);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Lifecycle_attention_also_lands_on_the_start_message_lane() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var lifecycleAttention = new Subject<string?>();
            var vm = new MainWindowViewModel(
                service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                lifecycleAttention: lifecycleAttention);
            using var activation = vm.Activator.Activate();

            lifecycleAttention.OnNext("The daemon didn't come up cleanly. Press Start daemon to try again.");
            await Assert.That(vm.StartMessage).IsEqualTo("The daemon didn't come up cleanly. Press Start daemon to try again.");
        });
    }

    /// A connect clears progress lines back to the standing identity report, in either order of arrival, and to
    /// nothing once the report is withdrawn.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    [NotInParallel("AvaloniaSession")]
    public async Task A_connect_resets_the_banner_to_the_standing_identity_report(bool reportFirst) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var identity = new BehaviorSubject<string?>(null);
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                identityReport: identity);
            using var activation = vm.Activator.Activate();
            const string report = "Daemon daemon-a is running for another server.";

            if (reportFirst) identity.OnNext(report);
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            if (!reportFirst) identity.OnNext(report);
            await Assert.That(vm.StartMessage).IsEqualTo(report);

            // Withdrawn after the connect that restored it, as a replace's own reconnect does: the banner clears.
            identity.OnNext(null);
            await Assert.That(vm.StartMessage).IsNull();
        });
    }

    // Supplied startAction runs instead of StartDaemonAsync.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task StartDaemonCommand_invokes_the_supplied_startAction_instead_of_StartDaemonAsync() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var calls = 0;
            CancellationToken? seen = null;
            Task StartAction(CancellationToken ct) {
                calls++;
                seen = ct;
                return Task.CompletedTask;
            }
            using var cts = new CancellationTokenSource();
            var vm = new MainWindowViewModel(service, cts.Token, TestActivity.New(), TimeProvider.System, StartAction);

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
            await vm.StartDaemonCommand.Execute().ToTask();

            await Assert.That(calls).IsEqualTo(1);
            await Assert.That(seen).IsEqualTo(cts.Token);
            await Assert.That(service.StartDaemonCallCount).IsEqualTo(0);
        });
    }

    // Navigation: the full surface-swap/teardown matrix lives in WorkspaceNavigationTests;
    // these two pin what the VM's own nullable-default seams promise.
    /// Every caller that predates workspaces passes no factory — and must keep landing on the
    /// tabbed shell rather than a half-built workspace or a throw.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Without_a_workspace_factory_the_window_stays_on_the_tabbed_shell() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System);

            vm.OpenSession("0123456789abcdef0123456789abcdef");
            vm.OpenSessionIfCurrent("0123456789abcdef0123456789abcdef", AgentOrigin.Local, vm.NavigationGeneration);

            await Assert.That(vm.CurrentWorkspace).IsNull();
        });
    }

    /// Shutdown releases the live workspace before rail disposal; later latch and close callbacks
    /// must remain safe after that disposal.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Shutdown_latch_can_repeat_after_the_session_rail_is_disposed() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var directory = new FakeAgentDirectory();
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
            var service = new FakeDaemonClientService();
            var tracked = 0;
            Task? teardown = null;
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id), rail: rail,
                trackWorkspaceTeardown: start => { tracked++; teardown = start(); });
            vm.OpenSession("session");
            var workspace = vm.CurrentWorkspace;
            await Assert.That(workspace).IsNotNull();

            // First shutdown request, UI teardown, then the confirmed shutdown request.
            vm.LatchShutdown();
            await Assert.That(vm.CurrentWorkspace).IsNull();
            await Assert.That(rail.OpenSessionKey).IsNull();
            await Assert.That(tracked).IsEqualTo(1);
            await teardown!;
            rail.Dispose();
            vm.LatchShutdown();
            // MainWindowCoordinator also releases the workspace from the final Closed event.
            vm.CloseWorkspace();

            await Assert.That(vm.CurrentWorkspace).IsNull();
            await Assert.That(tracked).IsEqualTo(1);
        });
    }

    /// The gate is app-lifetime, not per-window: MainWindowCoordinator can build a second window
    /// over the same composition, and a launch captured in the first must read as stale in the
    /// second — which only holds while both read ONE generation.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_navigation_gate_is_shared_across_the_windows_built_over_it() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var gate = new NavigationGate();
            using var directory = new FakeAgentDirectory();
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
            MainWindowViewModel Build() => new(
                service, CancellationToken.None, TestActivity.New(), TimeProvider.System, navigation: gate, rail: rail);

            var first = Build();
            var second = Build();
            var captured = first.NavigationGeneration;

            first.CloseWorkspace(); // close-to-hide in the first window

            await Assert.That(second.NavigationGeneration).IsEqualTo(first.NavigationGeneration);
            await Assert.That(second.NavigationGeneration).IsNotEqualTo(captured);

            first.LatchShutdown();
            await Assert.That(gate.ShutdownLatched).IsTrue();
            var shutdownGeneration = gate.Generation;
            rail.Dispose();
            second.CloseWorkspace(); // Late close without this window's local shutdown latch.
            await Assert.That(gate.Generation).IsEqualTo(shutdownGeneration);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Deactivation_disposes_subscriptions() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System);

            var activation = vm.Activator.Activate();
            service.SnapshotsSubject.OnNext(Snap(daemon: "daemon-a", active: 1, max: 5));
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));

            await Assert.That(vm.DaemonName).IsEqualTo("daemon-a");
            await Assert.That(vm.Alert).IsNull();

            activation.Dispose(); // window close

            var daemonNameAtDeactivation = vm.DaemonName;
            var stateAtDeactivation      = vm.State;

            service.SnapshotsSubject.OnNext(Snap(daemon: "daemon-b", active: 3, max: 5));
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));

            await Assert.That(vm.DaemonName).IsEqualTo(daemonNameAtDeactivation);
            await Assert.That(vm.Alert).IsNull();
            await Assert.That(vm.State).IsEqualTo(stateAtDeactivation);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task OpenSession_builds_the_workspace_and_reopening_the_same_id_is_a_noop() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var built = 0;
            var vm = NewVm(service,
                workspaceFactory: id => { built++; return NewWorkspace(service, id); });

            await Assert.That(vm.OpenSession("a1")).IsTrue();
            await Assert.That(built).IsEqualTo(1);

            await Assert.That(vm.OpenSession("a1")).IsTrue(); // same id: no teardown/rebuild of a live attach
            await Assert.That(built).IsEqualTo(1);

            vm.OpenSession("a2"); // different id still swaps
            await Assert.That(built).IsEqualTo(2);
        });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel("AvaloniaSession")]
    public async Task Opening_or_reopening_a_session_reveals_only_its_repository(bool remote) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            const string id = "a1";
            var row = AgentRow.FromLocal(WorkspaceFixtures.Agent(id, "claude", false, "/repos/alpha"),
                new RepoIdentity("path:/repos/alpha", "alpha"));
            RemoteSessionViewModel? remoteWorkspace = null;
            if (remote) remoteWorkspace = host.New(id);
            else host.Directory.Rows.AddOrUpdate(row);
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(WorkspaceFixtures.Agent("other", "claude", false, "/repos/beta"),
                new RepoIdentity("path:/repos/beta", "beta")));
            using var rail = new SessionRailViewModel(host.Directory, _ => { }, _ => { }, TimeProvider.System);
            var vm = NewVm(service, id => NewWorkspace(service, id), rail,
                originOf: _ => remote ? AgentOrigin.Remote : AgentOrigin.Local,
                remoteWorkspaceFactory: _ => remoteWorkspace, directory: host.Directory);
            foreach (var repo in rail.Groups) repo.ToggleCommand.Execute().Subscribe();
            var target = rail.Groups.Single(repo => repo.Sessions.Any(session => session.Id == id));
            var other = rail.Groups.Single(repo => repo != target);
            vm.OpenSessionIfCurrent(id, remote ? AgentOrigin.Remote : AgentOrigin.Local, vm.NavigationGeneration);
            await Assert.That(target.IsExpanded).IsTrue();
            await Assert.That(other.IsExpanded).IsFalse();
            await Assert.That(rail.OpenSessionKey).IsEqualTo($"{(remote ? "remote" : "local")}:{id}");
            var workspace = vm.CurrentWorkspace;
            target.ToggleCommand.Execute().Subscribe();
            vm.OpenSession(id);
            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(workspace);
            await Assert.That(target.IsExpanded).IsTrue();
            await Assert.That(other.IsExpanded).IsFalse();
            // Remember the navigation expansion if a refresh recreates the group.
            var current = host.Directory.Rows.Items.Single(r => r.Id == id);
            host.Directory.Rows.Remove(current.Key);
            host.Directory.Rows.AddOrUpdate(current);
            await Assert.That(rail.Groups.Single(repo => repo.Sessions.Any(session => session.Id == id)).IsExpanded).IsTrue();
            vm.CloseWorkspace();
            await workspace!.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Opening_a_session_reports_its_lane_owner_liveness_vendor_and_entry() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            using var probe = new UsageProbe();
            var service = new FakeDaemonClientService();
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(WorkspaceFixtures.Agent("a1", "codex", false, "/repos/alpha"),
                new RepoIdentity("path:/repos/alpha", "alpha")) with { OwnerIsViewer = true });
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(WorkspaceFixtures.Agent("a2", "something-new", false, "/repos/alpha"),
                new RepoIdentity("path:/repos/alpha", "alpha")));
            var vm = NewVm(service, id => NewWorkspace(service, id), directory: host.Directory, usage: probe.Usage);

            vm.OpenSession("a1", AgentOrigin.Local, AgentEntry.Rail);
            vm.OpenSession("a2", AgentOrigin.Local, AgentEntry.Notification);

            await Assert.That(probe.Values("agent_attached", "origin")).IsEquivalentTo(["this_machine", "this_machine"]);
            await Assert.That(probe.Values("agent_attached", "is_own")).IsEquivalentTo(["true", UsageProbe.Absent], CollectionOrdering.Matching);
            await Assert.That(probe.Values("agent_attached", "is_live")).IsEquivalentTo(["true", "true"]);
            await Assert.That(probe.Values("agent_attached", "vendor")).IsEquivalentTo(["codex", "other"], CollectionOrdering.Matching);
            await Assert.That(probe.Values("agent_attached", "entry")).IsEquivalentTo(["rail", "notification"], CollectionOrdering.Matching);
        });
    }

    /// A step through the history goes back to a session already opened once, which is no new open.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Reopening_the_open_session_sends_nothing() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var probe = new UsageProbe();
            var service = new FakeDaemonClientService();
            var vm = NewVm(service, id => NewWorkspace(service, id), usage: probe.Usage);

            vm.OpenSession("a1");
            vm.OpenSession("a1");
            vm.OpenSession("a2");
            await vm.GoBackCommand.Execute().ToTask();

            await Assert.That(vm.CurrentWorkspace!.AgentId).IsEqualTo("a1");
            await Assert.That(probe.Sent("agent_attached")).Count().IsEqualTo(2);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task OpenSession_reports_an_id_neither_lane_holds_as_not_opened() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id), originOf: _ => null);

            await Assert.That(vm.OpenSession("a1")).IsFalse();
            await Assert.That(vm.CurrentWorkspace).IsNull();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Rail_selection_follows_the_workspace() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            service.Agents.AddOrUpdate(new AgentStatusDto(
                "a1", "agent", "claude", "/dev/alpha", "Running", null, null, null, DateTime.UtcNow, null, null));
            var directory = new AgentDirectory(
                service, new FakeRemoteAgents(), new FakeServerLane(), new RepoIdentityResolver(_ => null), p => p, null, null,
                TimeProvider.System);
            var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id), rail: rail);

            vm.OpenSession("a1");
            await Assert.That(rail.OpenSessionKey).IsEqualTo("local:a1");
            await Assert.That(rail.Groups[0].Sessions[0].IsSelected).IsTrue();

            vm.CloseWorkspace();
            await Assert.That(rail.OpenSessionKey).IsNull();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Opening_a_remote_row_swaps_in_the_remote_host_and_close_tears_it_down() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var torn = 0;
            RemoteSessionViewModel? built = null;
            var vm = NewVm(service,
                workspaceFactory: id => NewWorkspace(service, id),
                originOf: id => id == "r1" ? AgentOrigin.Remote : AgentOrigin.Local,
                remoteWorkspaceFactory: id => built = host.New(id),
                trackWorkspaceTeardown: teardown => { torn++; _ = teardown(); });

            vm.OpenSession("r1");
            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(built);

            vm.OpenSession("r1"); // same id: no rebuild of the open host
            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(built);

            vm.CloseWorkspace();
            await Assert.That(vm.CurrentWorkspace).IsNull();
            await Assert.That(torn).IsEqualTo(1);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Refresh_work_command_refreshes_the_remote_workspace() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var vm = NewVm(service, originOf: _ => AgentOrigin.Remote,
                remoteWorkspaceFactory: id => host.New(id, "s1"));
            vm.OpenSession("r1");
            var work = vm.CurrentWorkspace!.WorkContext;
            await WorkspaceFixtures.WaitUntilAsync(() => host.WorkSource.Requested.Count == 1 && !work.IsReading,
                what: "remote work context loaded");
            await WorkspaceFixtures.WaitUntilAsync(() => ((System.Windows.Input.ICommand)vm.RefreshWorkCommand).CanExecute(null), what: "refresh enabled");
            await vm.RefreshWorkCommand.Execute().ToTask();
            await WorkspaceFixtures.WaitUntilAsync(() => host.WorkSource.Requested.Count == 2 && !work.IsReading,
                what: "remote work context refreshed");
            var workspace = vm.CurrentWorkspace;
            vm.CloseWorkspace();
            await workspace!.TeardownAsync();
        });
    }

    /// The origin decides the workspace, not the presence of a remote factory: a local id still
    /// gets the local one even while a remote factory is wired.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_local_row_still_opens_the_local_workspace_while_a_remote_factory_is_wired() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var remoteBuilt = 0;
            var vm = NewVm(service,
                workspaceFactory: id => NewWorkspace(service, id),
                originOf: _ => AgentOrigin.Local,
                remoteWorkspaceFactory: id => { remoteBuilt++; return host.New(id); });

            vm.OpenSession("a1");

            await Assert.That(vm.CurrentWorkspace).IsTypeOf<WorkspaceViewModel>();
            await Assert.That(remoteBuilt).IsEqualTo(0);
        });
    }

    /// The origin lookup and the factory are two reads of a cache a background recompute mutates:
    /// a row that vanishes between them yields no host, and the click must open nothing rather
    /// than fall through to the local workspace.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_remote_row_whose_host_cannot_be_built_opens_nothing() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var localBuilt = 0;
            var vm = NewVm(service,
                workspaceFactory: id => { localBuilt++; return NewWorkspace(service, id); },
                originOf: _ => AgentOrigin.Remote,
                remoteWorkspaceFactory: _ => null);

            vm.OpenSession("r1");

            await Assert.That(vm.CurrentWorkspace).IsNull();
            await Assert.That(localBuilt).IsEqualTo(0);
        });
    }

    /// An unproven twin pair keeps a row on each lane under one id, and the id alone resolves
    /// local: the rail's remote row says which lane it is, and the click must honour that — and
    /// then the local row's click must still swap back.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_explicit_origin_wins_over_the_id_lookup_for_a_row_on_both_lanes() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var remoteWorkspace = host.New("a1");
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(
                WorkspaceFixtures.Agent("a1", "claude", false, "/repos/kcap-cli"),
                new RepoIdentity("path:/repos/kcap-cli", "kcap-cli")));
            using var rail = new SessionRailViewModel(host.Directory, _ => { }, _ => { }, TimeProvider.System);
            var sessions = rail.Groups.SelectMany(repo => repo.Sessions).ToList();
            var local = sessions.Single(row => !row.IsRemote);
            var remote = sessions.Single(row => row.IsRemote);
            var vm = NewVm(service,
                rail: rail,
                workspaceFactory: id => NewWorkspace(service, id),
                originOf: _ => AgentOrigin.Local,
                remoteWorkspaceFactory: _ => remoteWorkspace,
                trackWorkspaceTeardown: teardown => _ = teardown());

            vm.OpenSession("a1", AgentOrigin.Remote);
            await Assert.That(vm.CurrentWorkspace).IsTypeOf<RemoteSessionViewModel>();
            await Assert.That(remote.IsSelected).IsTrue();
            await Assert.That(local.IsSelected).IsFalse();

            vm.OpenSession("a1", AgentOrigin.Local);
            await Assert.That(vm.CurrentWorkspace).IsTypeOf<WorkspaceViewModel>();
            await Assert.That(local.IsSelected).IsTrue();
            await Assert.That(remote.IsSelected).IsFalse();

            vm.CloseWorkspace();
            await Assert.That(sessions.Any(row => row.IsSelected)).IsFalse();
        });
    }

    /// The directory's own twin verdict plus one session id across both rows prove the move;
    /// the window then swaps to the local workspace on its own, keeping the tab in use.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_open_remote_host_whose_row_moved_to_this_machine_becomes_the_local_workspace_on_its_own() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(
                WorkspaceFixtures.Agent("other", "claude", false, "/repos/kcap-cli"),
                new RepoIdentity("path:/repos/kcap-cli", "kcap-cli")));
            using var rail = new SessionRailViewModel(host.Directory, _ => { }, _ => { }, TimeProvider.System);
            var vm = NewVm(service, rail: rail,
                workspaceFactory: id => NewWorkspace(service, id),
                originOf: _ => AgentOrigin.Remote,
                remoteWorkspaceFactory: id => host.New(id, "s1"),
                trackWorkspaceTeardown: teardown => _ = teardown(),
                directory: host.Directory);

            vm.OpenSession("r1");
            foreach (var repo in rail.Groups) repo.ToggleCommand.Execute().Subscribe();
            var remote = (RemoteSessionViewModel)vm.CurrentWorkspace!;
            await remote.ShowTerminalCommand.Execute().ToTask();
            await Assert.That(remote.IsTerminalActive).IsTrue();

            host.Directory.ProvenTwins.Add("r1");
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(
                WorkspaceFixtures.Agent("r1", "claude", hasTerminal: true, "/repos/kcap-cli", sessionId: "s1"),
                new RepoIdentity("path:/repos/kcap-cli", "kcap-cli")));
            host.Directory.Rows.Remove("remote:r1");

            await Assert.That(rail.Groups.Any(repo => repo.IsExpanded)).IsFalse();
            await Assert.That(remote.OriginChangedToLocal).IsTrue();
            await Assert.That(vm.CurrentWorkspace).IsTypeOf<WorkspaceViewModel>();
            await Assert.That(((WorkspaceViewModel)vm.CurrentWorkspace!).AgentId).IsEqualTo("r1");
            await Assert.That(((WorkspaceViewModel)vm.CurrentWorkspace!).IsTerminalActive).IsTrue();
            await Assert.That(rail.OpenSessionKey).IsEqualTo("local:r1");
            await Assert.That(rail.Groups.SelectMany(repo => repo.Sessions).Single(row => row.IsSelected).Key).IsEqualTo("local:r1");
        });
    }

    /// The carried-over tab is only ever one this agent has: the remote row guesses the terminal
    /// from the vendor family, while the local dto carries the daemon's own answer — and a blank
    /// pane is what that disagreement would otherwise leave in front.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    [NotInParallel("AvaloniaSession")]
    public async Task A_rebound_workspace_keeps_the_terminal_tab_only_while_its_agent_has_one(bool hasTerminal) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var vm = NewVm(service,
                workspaceFactory: id => NewWorkspace(service, id),
                originOf: _ => AgentOrigin.Remote,
                remoteWorkspaceFactory: id => host.New(id, "s1"),
                trackWorkspaceTeardown: teardown => _ = teardown(),
                directory: host.Directory);

            vm.OpenSession("r1");
            await ((RemoteSessionViewModel)vm.CurrentWorkspace!).ShowTerminalCommand.Execute().ToTask();

            host.Directory.ProvenTwins.Add("r1");
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(
                WorkspaceFixtures.Agent("r1", "claude", hasTerminal, "/repos/kcap-cli", sessionId: "s1"),
                new RepoIdentity("path:/repos/kcap-cli", "kcap-cli")));
            host.Directory.Rows.Remove("remote:r1");

            var local = (WorkspaceViewModel)vm.CurrentWorkspace!;
            await Assert.That(local.IsTerminalActive).IsTrue(); // no dto yet: nothing has said otherwise

            service.Agents.AddOrUpdate(WorkspaceFixtures.Agent("r1", "claude", hasTerminal, "/repos/kcap-cli", sessionId: "s1"));

            await Assert.That(local.IsTerminalActive).IsEqualTo(hasTerminal);
            await Assert.That(local.IsChatActive).IsEqualTo(!hasTerminal);
        });
    }

    /// The daemon dropping a row is not the end of the session while the server still shows the
    /// same agent live under the user's other daemon: the workspace follows it there.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_open_local_workspace_whose_row_the_daemon_dropped_becomes_the_remote_host_while_the_server_shows_it_live() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            using var rail = new SessionRailViewModel(host.Directory, _ => { }, _ => { }, TimeProvider.System);
            var vm = NewVm(service,
                rail: rail,
                workspaceFactory: id => NewWorkspace(service, id),
                originOf: id => host.Directory.Rows.Lookup($"local:{id}").HasValue ? AgentOrigin.Local
                    : host.Directory.Rows.Lookup($"remote:{id}").HasValue ? AgentOrigin.Remote : null,
                remoteWorkspaceFactory: id => host.New(id, "s1"),
                trackWorkspaceTeardown: teardown => _ = teardown(),
                directory: host.Directory);
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(
                WorkspaceFixtures.Agent("a1", "claude", hasTerminal: true, "/repos/kcap-cli", sessionId: "s1"),
                new RepoIdentity("path:/repos/kcap-cli", "kcap-cli")));

            vm.OpenSession("a1");
            var local = (WorkspaceViewModel)vm.CurrentWorkspace!;
            await local.ShowTerminalCommand.Execute().ToTask();

            host.Directory.Rows.AddOrUpdate(AgentRow.FromRemote(new AgentInstanceDto {
                AgentId = "a1", SessionId = "s1", Status = "Running", DaemonName = "work-mac", OwnerUserId = "u1",
                Vendor = "claude", RegisteredAt = DateTime.UtcNow,
            }));
            host.Directory.Rows.Remove("local:a1");

            await Assert.That(vm.CurrentWorkspace).IsTypeOf<RemoteSessionViewModel>();
            await Assert.That(((RemoteSessionViewModel)vm.CurrentWorkspace!).IsTerminalActive).IsTrue();
            await Assert.That(rail.OpenSessionKey).IsEqualTo("remote:a1");
            await Assert.That(rail.Groups.SelectMany(repo => repo.Sessions).Single(row => row.IsSelected).Key).IsEqualTo("remote:a1");
        });
    }

    /// A shared agent id is no evidence on its own — the dedup fails open — so a server row for
    /// another session is another agent, and the dropped row reads as the ended session it is.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_dropped_local_row_with_a_same_id_remote_row_for_another_session_keeps_the_local_workspace() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var vm = NewVm(service,
                workspaceFactory: id => NewWorkspace(service, id),
                originOf: id => host.Directory.Rows.Lookup($"local:{id}").HasValue ? AgentOrigin.Local
                    : host.Directory.Rows.Lookup($"remote:{id}").HasValue ? AgentOrigin.Remote : null,
                remoteWorkspaceFactory: id => host.New(id, "a-different-session"),
                trackWorkspaceTeardown: teardown => _ = teardown(),
                directory: host.Directory);
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(
                WorkspaceFixtures.Agent("a1", "claude", hasTerminal: true, "/repos/kcap-cli", sessionId: "s1"),
                new RepoIdentity("path:/repos/kcap-cli", "kcap-cli")));

            vm.OpenSession("a1");
            var local = vm.CurrentWorkspace;

            host.Directory.Rows.AddOrUpdate(AgentRow.FromRemote(new AgentInstanceDto {
                AgentId = "a1", SessionId = "a-different-session", Status = "Running", DaemonName = "work-mac",
                OwnerUserId = "u1", Vendor = "claude", RegisteredAt = DateTime.UtcNow,
            }));
            host.Directory.Rows.Remove("local:a1");

            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(local);
        });
    }

    /// With no live server row, a dropped local row is what it always was: the session ended,
    /// and the workspace stays to say so.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_dropped_local_row_with_no_server_row_keeps_the_local_workspace() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var vm = NewVm(service,
                workspaceFactory: id => NewWorkspace(service, id),
                originOf: _ => AgentOrigin.Local,
                remoteWorkspaceFactory: id => host.New(id, "s1"),
                trackWorkspaceTeardown: teardown => _ = teardown(),
                directory: host.Directory);
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(
                WorkspaceFixtures.Agent("a1", "claude", hasTerminal: true, "/repos/kcap-cli", sessionId: "s1"),
                new RepoIdentity("path:/repos/kcap-cli", "kcap-cli")));
            vm.OpenSession("a1");
            var local = vm.CurrentWorkspace;

            host.Directory.Rows.Remove("local:a1");

            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(local);
        });
    }

    /// An id on neither lane is not a local id: opening the local workspace for it would attach a
    /// terminal to an agent this machine never ran.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_id_with_no_origin_opens_nothing() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var localBuilt = 0;
            var remoteBuilt = 0;
            var vm = NewVm(service,
                workspaceFactory: id => { localBuilt++; return NewWorkspace(service, id); },
                originOf: _ => null,
                remoteWorkspaceFactory: id => { remoteBuilt++; return host.New(id); });

            vm.OpenSession("gone");

            await Assert.That(vm.CurrentWorkspace).IsNull();
            await Assert.That(localBuilt).IsEqualTo(0);
            await Assert.That(remoteBuilt).IsEqualTo(0);
        });
    }

    /// The latch means quiesce is already running: a lane change landing after it must open no
    /// workspace at all, the same refusal a click gets.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_row_changing_lanes_after_the_shutdown_latch_opens_nothing() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var vm = NewVm(service,
                workspaceFactory: id => NewWorkspace(service, id),
                originOf: _ => AgentOrigin.Local,
                remoteWorkspaceFactory: id => host.New(id, "s1"),
                trackWorkspaceTeardown: teardown => _ = teardown(),
                directory: host.Directory);
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(
                WorkspaceFixtures.Agent("a1", "claude", hasTerminal: true, "/repos/kcap-cli", sessionId: "s1"),
                new RepoIdentity("path:/repos/kcap-cli", "kcap-cli")));
            vm.OpenSession("a1");
            vm.LatchShutdown();

            host.Directory.Rows.AddOrUpdate(AgentRow.FromRemote(new AgentInstanceDto {
                AgentId = "a1", SessionId = "s1", Status = "Running", DaemonName = "work-mac", OwnerUserId = "u1",
                Vendor = "claude", RegisteredAt = DateTime.UtcNow,
            }));
            host.Directory.Rows.Remove("local:a1");

            await Assert.That(vm.CurrentWorkspace).IsNull();
        });
    }

    /// The registry can list the twin before it knows its session id: the proof completes when
    /// the id arrives, and the workspace follows then.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_dropped_local_row_follows_its_twin_once_the_twins_session_id_arrives() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var vm = NewVm(service,
                workspaceFactory: id => NewWorkspace(service, id),
                originOf: id => host.Directory.Rows.Lookup($"local:{id}").HasValue ? AgentOrigin.Local
                    : host.Directory.Rows.Lookup($"remote:{id}").HasValue ? AgentOrigin.Remote : null,
                remoteWorkspaceFactory: id => host.New(id, "s1"),
                trackWorkspaceTeardown: teardown => _ = teardown(),
                directory: host.Directory);
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(
                WorkspaceFixtures.Agent("a1", "claude", hasTerminal: true, "/repos/kcap-cli", sessionId: "s1"),
                new RepoIdentity("path:/repos/kcap-cli", "kcap-cli")));

            vm.OpenSession("a1");
            var local = vm.CurrentWorkspace;

            host.Directory.Rows.AddOrUpdate(AgentRow.FromRemote(new AgentInstanceDto {
                AgentId = "a1", SessionId = null, Status = "Running", DaemonName = "work-mac", OwnerUserId = "u1",
                Vendor = "claude", RegisteredAt = DateTime.UtcNow,
            }));
            host.Directory.Rows.Remove("local:a1");
            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(local);

            host.Directory.Rows.AddOrUpdate(AgentRow.FromRemote(new AgentInstanceDto {
                AgentId = "a1", SessionId = "s1", Status = "Running", DaemonName = "work-mac", OwnerUserId = "u1",
                Vendor = "claude", RegisteredAt = DateTime.UtcNow,
            }));
            await Assert.That(vm.CurrentWorkspace).IsTypeOf<RemoteSessionViewModel>();
        });
    }

    /// A proof the host cannot act on — the twin is gone again by the time its revision is
    /// handled — must not spend the watch: the next proof still rebinds.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_rebind_the_remote_host_cannot_be_built_for_keeps_watching() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var builds = 0;
            var vm = NewVm(service,
                workspaceFactory: id => NewWorkspace(service, id),
                originOf: id => host.Directory.Rows.Lookup($"local:{id}").HasValue ? AgentOrigin.Local
                    : host.Directory.Rows.Lookup($"remote:{id}").HasValue ? AgentOrigin.Remote : null,
                remoteWorkspaceFactory: id => ++builds == 1 ? null : host.New(id, "s1"),
                trackWorkspaceTeardown: teardown => _ = teardown(),
                directory: host.Directory);
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(
                WorkspaceFixtures.Agent("a1", "claude", hasTerminal: true, "/repos/kcap-cli", sessionId: "s1"),
                new RepoIdentity("path:/repos/kcap-cli", "kcap-cli")));

            vm.OpenSession("a1");
            var local = vm.CurrentWorkspace;

            host.Directory.Rows.AddOrUpdate(AgentRow.FromRemote(new AgentInstanceDto {
                AgentId = "a1", SessionId = "s1", Status = "Running", DaemonName = "work-mac", OwnerUserId = "u1",
                Vendor = "claude", RegisteredAt = DateTime.UtcNow,
            }));
            host.Directory.Rows.Remove("local:a1");
            await Assert.That(builds).IsEqualTo(1);
            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(local);

            host.Directory.Rows.AddOrUpdate(AgentRow.FromRemote(new AgentInstanceDto {
                AgentId = "a1", SessionId = "s1", Status = "Running", DaemonName = "work-mac", OwnerUserId = "u1",
                Vendor = "claude", PrTitle = "renamed", RegisteredAt = DateTime.UtcNow,
            }));
            await Assert.That(vm.CurrentWorkspace).IsTypeOf<RemoteSessionViewModel>();
        });
    }

    /// The rail footer's two halves part company: Documentation opens through the link policy with
    /// no feedback action in sight, while the report items are inert until one exists.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Footer_help_commands_follow_the_feedback_action() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var opened = new List<FeedbackCategory>();
            var opener = new RecordingOpener();
            var without = NewVm(new FakeDaemonClientService());
            var with = NewVm(new FakeDaemonClientService(), openFeedback: opened.Add, opener: opener);

            await Assert.That(without.CanOpenFeedback).IsFalse();
            await Assert.That(with.CanOpenFeedback).IsTrue();
            await with.OpenFeedbackCommand.Execute(FeedbackCategory.Feedback).ToTask();
            await with.OpenDocsCommand.Execute().ToTask();
            await Assert.That(opened).IsEquivalentTo([FeedbackCategory.Feedback]);
            await Assert.That(opener.Opened).IsEquivalentTo([AppMenuBar.DocsUrl]);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Changelog_opens_through_the_link_policy() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var opener = new RecordingOpener();
            var vm = NewVm(new FakeDaemonClientService(), opener: opener);

            await vm.OpenChangelogCommand.Execute().ToTask();

            await Assert.That(opener.Opened).IsEquivalentTo([AppMenuBar.ChangelogUrl]);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Background_priority_shows_only_while_connected_and_the_failure_text_always() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var background = new BehaviorSubject<bool>(true);
            var reload = new BehaviorSubject<ReloadState?>(new ReloadState(ReloadOutcomeKind.Failed, "unit_missing", 1, "daemon-a", 1));
            var reloading = new BehaviorSubject<bool>(false);
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                backgroundPriority: background, reloadState: reload, isReloading: reloading, reloadDaemon: _ => Task.CompletedTask);
            using var activation = vm.Activator.Activate();
            var canReload = false;
            using var canExecuteSub = vm.ReloadDaemonCommand.CanExecute.Subscribe(x => canReload = x);

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
            await Assert.That(vm.BackgroundPriority).IsFalse();
            await Assert.That(vm.BackgroundPriorityText).IsNull();
            await Assert.That(canReload).IsFalse();
            await Assert.That(vm.ReloadFailureText).IsEqualTo(ReloadCopy.For(reload.Value!));
            await Assert.That(vm.ShowsReloadBlock).IsTrue();

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            await Assert.That(vm.BackgroundPriority).IsTrue();
            await Assert.That(vm.BackgroundPriorityText).IsEqualTo(MainWindowViewModel.BackgroundPriorityMessage);
            await Assert.That(canReload).IsTrue();

            reloading.OnNext(true);
            await Assert.That(vm.IsReloading).IsTrue();
            await Assert.That(canReload).IsFalse();

            reloading.OnNext(false);
            reload.OnNext(null);
            background.OnNext(false);
            await Assert.That(vm.ReloadFailureText).IsNull();
            await Assert.That(vm.ShowsReloadBlock).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Rail_attention_combines_session_footer_and_daemon_recovery_changes() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            service.SnapshotsSubject.OnNext(Snap(connection: "connected"));
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            using var directory = new FakeAgentDirectory();
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
            using var background = new BehaviorSubject<bool>(false);
            using var reload = new BehaviorSubject<ReloadState?>(null);
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                rail: rail, backgroundPriority: background, reloadState: reload);
            using var activation = vm.Activator.Activate();
            await Assert.That(vm.RailAttention.HasAttention).IsFalse();

            var row = AgentRow.FromLocal(new AgentStatusDto("a", "agent", "claude", "/repo", "Running", null, null, null,
                DateTime.UtcNow, null, null, AwaitingInput: true), new RepoIdentity("repo", "repo"));
            directory.Rows.AddOrUpdate(row);
            await Assert.That(vm.RailAttention.Text).IsEqualTo("1 session needs you");
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_incompatible", null));
            await Assert.That(vm.RailAttention.Text).Contains(vm.Alert!.Text);
            await Assert.That(vm.RailAttention.Tone).IsEqualTo(StatusColors.Disrupted);
            background.OnNext(true);
            await Assert.That(vm.RailAttention.Text.Contains(MainWindowViewModel.BackgroundPriorityMessage, StringComparison.Ordinal)).IsFalse();

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            await Assert.That(vm.RailAttention.Text).Contains(MainWindowViewModel.BackgroundPriorityMessage);
            var failure = new ReloadState(ReloadOutcomeKind.Unconfirmed, "unconfirmed", null, "daemon-a", 1);
            reload.OnNext(failure);
            await Assert.That(vm.RailAttention.Text).Contains(ReloadCopy.For(failure));
            directory.Rows.RemoveKey(row.Key);
            background.OnNext(false);
            await Assert.That(vm.RailAttention.SessionCount).IsEqualTo(0);
            await Assert.That(vm.RailAttention.HasAttention).IsTrue();
            reload.OnNext(null);
            await Assert.That(vm.RailAttention.HasAttention).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_view_model_built_while_unreachable_shows_the_replayed_failure() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
            var reload = new BehaviorSubject<ReloadState?>(new ReloadState(ReloadOutcomeKind.Unconfirmed, "unconfirmed", null, "daemon-a", 1));
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System, reloadState: reload);
            using var activation = vm.Activator.Activate();
            await Assert.That(vm.ReloadFailureText).IsEqualTo(ReloadCopy.For(reload.Value!));
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Reload_command_can_execute_when_activated_while_already_connected() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                backgroundPriority: new BehaviorSubject<bool>(true), isReloading: new BehaviorSubject<bool>(false),
                reloadDaemon: _ => Task.CompletedTask);
            using var activation = vm.Activator.Activate();

            var canExecute = false;
            using (vm.ReloadDaemonCommand.CanExecute.Subscribe(x => canExecute = x)) { }
            await Assert.That(canExecute).IsTrue();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Reload_command_runs_the_controller_action_only_when_it_can() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var calls = 0;
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                backgroundPriority: new BehaviorSubject<bool>(true), isReloading: new BehaviorSubject<bool>(false),
                reloadDaemon: _ => { calls++; return Task.CompletedTask; });
            using var activation = vm.Activator.Activate();

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
            await vm.ReloadDaemonCommand.Execute().ToTask();
            await Assert.That(calls).IsEqualTo(1);

            service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
            var canExecute = false;
            using (vm.ReloadDaemonCommand.CanExecute.Subscribe(x => canExecute = x)) { }
            await Assert.That(canExecute).IsFalse();
        });
    }

    // ── server rows and the ended hand-off ─────────────────────────────────────────────────────

    static AgentStatusDto LocalWithSession(string id, string sessionId, string status = "Running") =>
        WorkspaceFixtures.Agent(id, "claude", false, "/repos/alpha", sessionId: sessionId) with { Status = status };

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Opening_a_server_row_selects_its_server_key() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            host.Directory.Rows.AddOrUpdate(RemoteHost.ServerRow("S"));
            using var rail = new SessionRailViewModel(host.Directory, _ => { }, _ => { }, TimeProvider.System);
            RemoteSessionViewModel? built = null;
            var vm = NewVm(service, rail: rail, originOf: _ => AgentOrigin.Server,
                serverWorkspaceFactory: id => built = host.NewServer(id), directory: host.Directory);

            await Assert.That(vm.OpenSession("S", AgentOrigin.Server)).IsTrue();
            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(built);
            await Assert.That(built!.IsSessionOnly).IsTrue();
            await Assert.That(rail.OpenSessionKey).IsEqualTo("server:S");

            vm.OpenSession("S", AgentOrigin.Server);
            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(built);
            vm.CloseWorkspace();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_completed_local_workspace_hands_off_to_the_server_row_within_the_grace() {
        // A real WorkspaceViewModel's status pushes reach the UI dispatcher, so this runs on a pumped one.
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var time = new FakeTimeProvider();
            service.Agents.AddOrUpdate(LocalWithSession("a1", "S"));
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(LocalWithSession("a1", "S"), new RepoIdentity("path:/repos/alpha", "alpha")));
            using var rail = new SessionRailViewModel(host.Directory, _ => { }, _ => { }, TimeProvider.System);
            RemoteSessionViewModel? built = null;
            var vm = NewVm(service, id => NewWorkspace(service, id), rail,
                originOf: id => id == "S" ? AgentOrigin.Server : AgentOrigin.Local,
                serverWorkspaceFactory: id => built = host.NewServer(id), directory: host.Directory, time: time);
            vm.OpenSession("a1", AgentOrigin.Local);
            _ = vm.CurrentWorkspace;

            service.Agents.AddOrUpdate(LocalWithSession("a1", "S", "Completed"));
            host.Directory.Rows.Edit(rows => {
                rows.RemoveKey("local:a1");
                rows.AddOrUpdate(RemoteHost.ServerRow("S"));
            });

            await WorkspaceFixtures.WaitUntilAsync(() => built is not null && ReferenceEquals(vm.CurrentWorkspace, built), what: "hand-off to the server row");
            await Assert.That(built!.IsSessionOnly).IsTrue();
            await Assert.That(rail.OpenSessionKey).IsEqualTo("server:S");
            vm.CloseWorkspace();
        });
    }

    /// A scope switch or a daemon row taking the session removes the server row too; only the
    /// server's own word that the session is gone closes the workspace.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_session_only_workspace_survives_a_transient_row_removal() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            host.Directory.Rows.AddOrUpdate(RemoteHost.ServerRow("S"));
            var vm = NewVm(service, originOf: _ => AgentOrigin.Server,
                serverWorkspaceFactory: id => host.NewServer(id), directory: host.Directory, sessions: host.Sessions);
            vm.OpenSession("S", AgentOrigin.Server);
            var open = vm.CurrentWorkspace;

            host.Directory.Rows.Remove("server:S");
            host.Directory.Rows.AddOrUpdate(RemoteHost.ServerRow("S"));

            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(open);
            vm.CloseWorkspace();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_session_only_workspace_closes_when_the_server_drops_the_session() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            host.Directory.Rows.AddOrUpdate(RemoteHost.ServerRow("S"));
            var vm = NewVm(service, originOf: _ => AgentOrigin.Server,
                serverWorkspaceFactory: id => host.NewServer(id), directory: host.Directory, sessions: host.Sessions);
            vm.OpenSession("S", AgentOrigin.Server);

            host.Sessions.DroppedSubject.OnNext("S");

            await Assert.That(vm.CurrentWorkspace).IsNull();
        });
    }

    /// A daemon has taken the session up: the live workspace is the one to show.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_session_only_workspace_follows_the_session_onto_a_daemon_row() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            host.Directory.Rows.AddOrUpdate(RemoteHost.ServerRow("S", "active"));
            var vm = NewVm(service, id => NewWorkspace(service, id),
                originOf: id => id == "S" ? AgentOrigin.Server : AgentOrigin.Local,
                serverWorkspaceFactory: id => host.NewServer(id, "active"), directory: host.Directory, sessions: host.Sessions);
            vm.OpenSession("S", AgentOrigin.Server);

            service.Agents.AddOrUpdate(LocalWithSession("a1", "S"));
            host.Directory.Rows.Edit(rows => {
                rows.RemoveKey("server:S");
                rows.AddOrUpdate(AgentRow.FromLocal(LocalWithSession("a1", "S"), new RepoIdentity("path:/repos/alpha", "alpha")));
            });

            await WorkspaceFixtures.WaitUntilAsync(() => vm.CurrentWorkspace is WorkspaceViewModel { AgentId: "a1" }, what: "the local workspace");
            vm.CloseWorkspace();
        });
    }

    /// Dropping the server row lets a completed daemon row for the same session show again; that row
    /// is no takeover, and the server's word that the session is gone closes the workspace.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_dropped_session_closes_even_when_a_completed_daemon_row_resurfaces() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            host.Directory.Rows.AddOrUpdate(RemoteHost.ServerRow("S"));
            service.Agents.AddOrUpdate(LocalWithSession("a1", "S", "Completed"));
            var vm = NewVm(service, id => NewWorkspace(service, id),
                originOf: id => id == "S" ? AgentOrigin.Server : AgentOrigin.Local,
                serverWorkspaceFactory: id => host.NewServer(id), directory: host.Directory, sessions: host.Sessions);
            vm.OpenSession("S", AgentOrigin.Server);

            host.Directory.Rows.Edit(rows => {
                rows.RemoveKey("server:S");
                rows.AddOrUpdate(AgentRow.FromLocal(LocalWithSession("a1", "S", "Completed"), new RepoIdentity("path:/repos/alpha", "alpha")));
            });
            host.Sessions.DroppedSubject.OnNext("S");

            await WorkspaceFixtures.WaitUntilAsync(() => vm.CurrentWorkspace is null, what: "closed on the drop");
        });
    }

    /// While the local daemon reports another server, a local row sharing the id is another session.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_session_only_workspace_ignores_a_local_row_from_another_server() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            host.Directory.LocalOnAppServer.OnNext(false);
            var service = new FakeDaemonClientService();
            host.Directory.Rows.AddOrUpdate(RemoteHost.ServerRow("S", "active"));
            service.Agents.AddOrUpdate(LocalWithSession("a1", "S"));
            var vm = NewVm(service, id => NewWorkspace(service, id),
                originOf: id => id == "S" ? AgentOrigin.Server : AgentOrigin.Local,
                serverWorkspaceFactory: id => host.NewServer(id, "active"), directory: host.Directory, sessions: host.Sessions);
            vm.OpenSession("S", AgentOrigin.Server);
            var open = vm.CurrentWorkspace;

            host.Directory.Rows.Edit(rows => {
                rows.RemoveKey("server:S");
                rows.AddOrUpdate(AgentRow.FromLocal(LocalWithSession("a1", "S"), new RepoIdentity("path:/repos/alpha", "alpha")));
            });

            await Task.Delay(100);
            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(open);
            vm.CloseWorkspace();
        });
    }

    /// A row the daemon lane no longer vouches for is history on display, not a takeover.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_cached_local_row_without_its_socket_is_no_takeover() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            host.Directory.LocalConnected = false;
            var service = new FakeDaemonClientService();
            host.Directory.Rows.AddOrUpdate(RemoteHost.ServerRow("S"));
            service.Agents.AddOrUpdate(LocalWithSession("a1", "S"));
            var vm = NewVm(service, id => NewWorkspace(service, id),
                originOf: id => id == "S" ? AgentOrigin.Server : AgentOrigin.Local,
                serverWorkspaceFactory: id => host.NewServer(id), directory: host.Directory, sessions: host.Sessions);
            vm.OpenSession("S", AgentOrigin.Server);
            var open = vm.CurrentWorkspace;

            host.Directory.Rows.Edit(rows => {
                rows.RemoveKey("server:S");
                rows.AddOrUpdate(AgentRow.FromLocal(LocalWithSession("a1", "S"), new RepoIdentity("path:/repos/alpha", "alpha")));
            });

            await Task.Delay(100);
            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(open);
            vm.CloseWorkspace();
        });
    }

    /// One changeset can carry a live revision and the end together; the directory's state when the
    /// change is read is what counts.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_live_revision_in_the_same_changeset_as_the_end_does_not_cancel_the_hand_off() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var time = new FakeTimeProvider();
            var repo = new RepoIdentity("path:/repos/alpha", "alpha");
            service.Agents.AddOrUpdate(LocalWithSession("a1", "S"));
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(LocalWithSession("a1", "S"), repo));
            RemoteSessionViewModel? built = null;
            var vm = NewVm(service, id => NewWorkspace(service, id),
                originOf: id => id == "S" ? AgentOrigin.Server : AgentOrigin.Local,
                serverWorkspaceFactory: id => built = host.NewServer(id), directory: host.Directory, time: time, sessions: host.Sessions);
            vm.OpenSession("a1", AgentOrigin.Local);
            service.Agents.AddOrUpdate(LocalWithSession("a1", "S", "Completed"));

            host.Directory.Rows.Edit(rows => {
                rows.AddOrUpdate(AgentRow.FromLocal(LocalWithSession("a1", "S") with { Title = "still running" }, repo));
                rows.RemoveKey("local:a1");
                rows.AddOrUpdate(RemoteHost.ServerRow("S"));
            });

            await WorkspaceFixtures.WaitUntilAsync(() => built is not null && ReferenceEquals(vm.CurrentWorkspace, built), what: "hand-off despite the live revision");
            vm.CloseWorkspace();
        });
    }

    /// A session id names a session only within one server: while the local daemon reports another
    /// one, a listed session sharing the id is somebody else's.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_completed_local_workspace_closes_when_the_daemon_is_on_another_server() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            host.Directory.LocalOnAppServer.OnNext(false);
            var service = new FakeDaemonClientService();
            var time = new FakeTimeProvider();
            service.Agents.AddOrUpdate(LocalWithSession("a1", "S"));
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(LocalWithSession("a1", "S"), new RepoIdentity("path:/repos/alpha", "alpha")));
            host.Directory.Rows.AddOrUpdate(RemoteHost.ServerRow("S"));
            var vm = NewVm(service, id => NewWorkspace(service, id),
                originOf: _ => AgentOrigin.Local, serverWorkspaceFactory: id => host.NewServer(id), directory: host.Directory, time: time);
            vm.OpenSession("a1", AgentOrigin.Local);

            service.Agents.AddOrUpdate(LocalWithSession("a1", "S", "Completed"));

            await WorkspaceFixtures.WaitUntilAsync(() => vm.CurrentWorkspace is null, what: "closed without a hand-off");
        });
    }

    /// While the directory still carries the row as running, only a change to that row can mean it
    /// came back; another session's revision proves nothing about it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_unrelated_directory_change_does_not_cancel_the_hand_off() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var time = new FakeTimeProvider();
            service.Agents.AddOrUpdate(LocalWithSession("a1", "S"));
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(LocalWithSession("a1", "S"), new RepoIdentity("path:/repos/alpha", "alpha")));
            RemoteSessionViewModel? built = null;
            var vm = NewVm(service, id => NewWorkspace(service, id),
                originOf: id => id == "S" ? AgentOrigin.Server : AgentOrigin.Local,
                serverWorkspaceFactory: id => built = host.NewServer(id), directory: host.Directory, time: time);
            vm.OpenSession("a1", AgentOrigin.Local);

            service.Agents.AddOrUpdate(LocalWithSession("a1", "S", "Completed"));
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(LocalWithSession("other", "T"), new RepoIdentity("path:/repos/beta", "beta")));
            host.Directory.Rows.Edit(rows => {
                rows.RemoveKey("local:a1");
                rows.AddOrUpdate(RemoteHost.ServerRow("S"));
            });

            await WorkspaceFixtures.WaitUntilAsync(() => built is not null && ReferenceEquals(vm.CurrentWorkspace, built), what: "hand-off despite an unrelated change");
            vm.CloseWorkspace();
        });
    }

    /// The daemon reports the hook's GUID as spelled; the server lists it as 32 hex digits.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_completed_local_workspace_hands_off_when_the_server_spells_the_session_without_dashes() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            const string hook = "0D1E2F30-4455-6677-8899-AABBCCDDEEFF";
            const string filed = "0d1e2f30445566778899aabbccddeeff";
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var time = new FakeTimeProvider();
            service.Agents.AddOrUpdate(LocalWithSession("a1", hook));
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(LocalWithSession("a1", hook), new RepoIdentity("path:/repos/alpha", "alpha")));
            using var rail = new SessionRailViewModel(host.Directory, _ => { }, _ => { }, TimeProvider.System);
            RemoteSessionViewModel? built = null;
            var vm = NewVm(service, id => NewWorkspace(service, id), rail,
                originOf: id => id == filed ? AgentOrigin.Server : AgentOrigin.Local,
                serverWorkspaceFactory: id => built = host.NewServer(id), directory: host.Directory, time: time);
            vm.OpenSession("a1", AgentOrigin.Local);

            service.Agents.AddOrUpdate(LocalWithSession("a1", hook, "Completed"));
            host.Directory.Rows.Edit(rows => {
                rows.RemoveKey("local:a1");
                rows.AddOrUpdate(RemoteHost.ServerRow(filed));
            });

            await WorkspaceFixtures.WaitUntilAsync(() => built is not null && ReferenceEquals(vm.CurrentWorkspace, built), what: "hand-off to the server row");
            await Assert.That(rail.OpenSessionKey).IsEqualTo($"server:{filed}");
            vm.CloseWorkspace();
        });
    }

    /// The server can take longer than the grace to list a stopped session as ended. While the rail
    /// still shows the finished row the workspace stays selected; it closes once the row is gone.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_completed_local_workspace_closes_only_once_its_row_leaves_the_rail() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var time = new FakeTimeProvider();
            var repo = new RepoIdentity("path:/repos/alpha", "alpha");
            service.Agents.AddOrUpdate(LocalWithSession("a1", "S"));
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(LocalWithSession("a1", "S"), repo));
            var vm = NewVm(service, id => NewWorkspace(service, id),
                originOf: _ => AgentOrigin.Local, serverWorkspaceFactory: id => host.NewServer(id), directory: host.Directory, time: time);
            vm.OpenSession("a1", AgentOrigin.Local);
            var local = vm.CurrentWorkspace;

            service.Agents.AddOrUpdate(LocalWithSession("a1", "S", "Completed"));
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(LocalWithSession("a1", "S", "Completed"), repo));
            await WorkspaceFixtures.WaitUntilAsync(() => ((WorkspaceViewModel)local!).SessionEnded, what: "the agent's end reached the workspace");

            time.Advance(AgentDirectory.HandoverGrace + TimeSpan.FromSeconds(1));
            await Task.Delay(100);
            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(local);

            host.Directory.Rows.RemoveKey("local:a1");
            await WorkspaceFixtures.WaitUntilAsync(() => vm.CurrentWorkspace is null, what: "closed once the rail dropped the row");
        });
    }

    /// Past the grace, a server row that lists the session ended still takes the workspace over.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_completed_local_workspace_hands_off_to_a_server_row_that_arrives_after_the_grace() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var time = new FakeTimeProvider();
            var repo = new RepoIdentity("path:/repos/alpha", "alpha");
            service.Agents.AddOrUpdate(LocalWithSession("a1", "S"));
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(LocalWithSession("a1", "S"), repo));
            using var rail = new SessionRailViewModel(host.Directory, _ => { }, _ => { }, TimeProvider.System);
            RemoteSessionViewModel? built = null;
            var vm = NewVm(service, id => NewWorkspace(service, id), rail,
                originOf: id => id == "S" ? AgentOrigin.Server : AgentOrigin.Local,
                serverWorkspaceFactory: id => built = host.NewServer(id), directory: host.Directory, time: time);
            vm.OpenSession("a1", AgentOrigin.Local);
            var local = vm.CurrentWorkspace;

            service.Agents.AddOrUpdate(LocalWithSession("a1", "S", "Completed"));
            host.Directory.Rows.AddOrUpdate(AgentRow.FromLocal(LocalWithSession("a1", "S", "Completed"), repo));
            await WorkspaceFixtures.WaitUntilAsync(() => ((WorkspaceViewModel)local!).SessionEnded, what: "the agent's end reached the workspace");
            time.Advance(AgentDirectory.HandoverGrace + TimeSpan.FromSeconds(1));
            await Task.Delay(100);
            await Assert.That(rail.OpenSessionKey).IsEqualTo("local:a1");

            host.Directory.Rows.Edit(rows => {
                rows.RemoveKey("local:a1");
                rows.AddOrUpdate(RemoteHost.ServerRow("S"));
            });

            await WorkspaceFixtures.WaitUntilAsync(() => built is not null && ReferenceEquals(vm.CurrentWorkspace, built), what: "hand-off after the grace");
            await Assert.That(rail.OpenSessionKey).IsEqualTo("server:S");
            vm.CloseWorkspace();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_failed_local_workspace_keeps_todays_behaviour() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            service.Agents.AddOrUpdate(LocalWithSession("a1", "S"));
            host.Directory.Rows.AddOrUpdate(RemoteHost.ServerRow("S"));
            var vm = NewVm(service, id => NewWorkspace(service, id),
                originOf: _ => AgentOrigin.Local, serverWorkspaceFactory: id => host.NewServer(id), directory: host.Directory);
            vm.OpenSession("a1", AgentOrigin.Local);

            service.Agents.AddOrUpdate(LocalWithSession("a1", "S", "Failed"));

            await WorkspaceFixtures.WaitUntilAsync(() => vm.CurrentWorkspace is null, what: "closed on failure");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_removed_remote_row_hands_off_once_the_server_lists_the_session_ended() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var time = new FakeTimeProvider();
            RemoteSessionViewModel? built = null;
            var vm = NewVm(service, originOf: id => id == "S" ? AgentOrigin.Server : AgentOrigin.Remote,
                remoteWorkspaceFactory: id => host.New(id, "S"), serverWorkspaceFactory: id => built = host.NewServer(id),
                directory: host.Directory, time: time);
            vm.OpenSession("r1", AgentOrigin.Remote);
            var remote = vm.CurrentWorkspace;

            host.Directory.Rows.RemoveKey("remote:r1");
            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(remote);

            host.Directory.Rows.AddOrUpdate(RemoteHost.ServerRow("S"));
            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(built);
            await Assert.That(built!.IsSessionOnly).IsTrue();
            vm.CloseWorkspace();
        });
    }

    /// The server drops a stopped session from its live listing before its ended listing carries it:
    /// the listing keeps the session meanwhile, and the hand-off still lands however long that takes.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_removed_remote_row_keeps_its_session_listed_and_hands_off_after_the_grace() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var time = new FakeTimeProvider();
            RemoteSessionViewModel? built = null;
            var vm = NewVm(service, originOf: id => id == "S" ? AgentOrigin.Server : AgentOrigin.Remote,
                remoteWorkspaceFactory: id => host.New(id, "S"), serverWorkspaceFactory: id => built = host.NewServer(id),
                directory: host.Directory, time: time, sessions: host.Sessions);
            vm.OpenSession("r1", AgentOrigin.Remote);
            var remote = vm.CurrentWorkspace;

            host.Directory.Rows.RemoveKey("remote:r1");
            await Assert.That(host.Sessions.Kept).IsEqualTo("S");
            time.Advance(AgentDirectory.HandoverGrace + TimeSpan.FromSeconds(1));
            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(remote);

            host.Directory.Rows.AddOrUpdate(RemoteHost.ServerRow("S"));
            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(built);
            vm.CloseWorkspace();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_remote_row_that_returns_within_the_grace_cancels_the_hand_off() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var time = new FakeTimeProvider();
            var vm = NewVm(service, originOf: id => id == "S" ? AgentOrigin.Server : AgentOrigin.Remote,
                remoteWorkspaceFactory: id => host.New(id, "S"), serverWorkspaceFactory: id => host.NewServer(id),
                directory: host.Directory, time: time);
            vm.OpenSession("r1", AgentOrigin.Remote);
            var remote = vm.CurrentWorkspace;
            var row = host.Directory.Rows.Lookup("remote:r1").Value;

            host.Directory.Rows.RemoveKey("remote:r1");
            host.Directory.Rows.AddOrUpdate(row);
            host.Directory.Rows.AddOrUpdate(RemoteHost.ServerRow("S"));

            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(remote);
            time.Advance(AgentDirectory.HandoverGrace + TimeSpan.FromSeconds(1));
            await Assert.That(vm.CurrentWorkspace).IsSameReferenceAs(remote);
            vm.CloseWorkspace();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task New_session_points_the_launcher_at_the_selected_sessions_repository() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = new TempDir();
            string repo = tmp.CreateDir("alpha");
            using var host = new RemoteHost();
            var service = new FakeDaemonClientService();
            var row = AgentRow.FromLocal(WorkspaceFixtures.Agent("a1", "claude", false, repo), new RepoIdentity("path:" + repo, "alpha"));
            host.Directory.Rows.AddOrUpdate(row);
            using var rail = new SessionRailViewModel(host.Directory, _ => { }, _ => { }, TimeProvider.System);
            using var home = new HomeViewModel(service, new AppStateStore(tmp.PathTo("app-state.json")), new UnusedLaunchClient(),
                () => Task.FromResult(Array.Empty<string>()), TimeProvider.System);
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                workspaceFactory: id => NewWorkspace(service, id), rail: rail, directory: host.Directory, home: home);
            vm.OpenSession("a1");
            await Assert.That(rail.OpenSessionKey).IsEqualTo(row.Key);

            await vm.NewSessionCommand.Execute().ToTask();

            await Assert.That(vm.CurrentWorkspace).IsNull();
            await Assert.That(home.SelectedRepoPath).IsEqualTo(PlatformPaths.Normalize(repo));
        });
    }

    /// Hide-to-tray releases the workspace, and every trip back reopens the same session, selected
    /// in the rail and on the tab it showed, rather than the launcher.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Coming_back_from_the_tray_reopens_the_session_on_its_tab() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            service.Agents.AddOrUpdate(new AgentStatusDto(
                "a1", "agent", "claude", "/dev/alpha", "Running", null, null, null, DateTime.UtcNow, null, null));
            var directory = new AgentDirectory(
                service, new FakeRemoteAgents(), new FakeServerLane(), new RepoIdentityResolver(_ => null), p => p, null, null,
                TimeProvider.System);
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id), rail: rail,
                trackWorkspaceTeardown: teardown => _ = teardown());
            vm.OpenSession("a1");
            await ((WorkspaceViewModel)vm.CurrentWorkspace!).ShowTerminalCommand.Execute().ToTask();

            for (var trip = 0; trip < 3; trip++) {
                vm.ParkWorkspace();
                await Assert.That(vm.CurrentWorkspace).IsNull();

                vm.RestoreParkedWorkspace();
                await Assert.That(vm.CurrentWorkspace?.AgentId).IsEqualTo("a1");
                await Assert.That(((WorkspaceViewModel)vm.CurrentWorkspace!).IsTerminalActive).IsTrue();
                await Assert.That(rail.OpenSessionKey).IsEqualTo("local:a1");
            }
            vm.CloseWorkspace();
        });
    }

    /// The window's Closed callback can park again after the hide already did: the second park,
    /// with nothing open, must not forget the session.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_repeated_park_keeps_the_session_the_first_one_remembered() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id), trackWorkspaceTeardown: teardown => _ = teardown());
            vm.OpenSession("a1");

            vm.ParkWorkspace();
            vm.ParkWorkspace();
            vm.RestoreParkedWorkspace();

            await Assert.That(vm.CurrentWorkspace?.AgentId).IsEqualTo("a1");
            vm.CloseWorkspace();
        });
    }

    /// A notification opened another session while the window was hidden: that is where the user
    /// is going, so the parked session is not brought back over it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_session_opened_while_hidden_wins_over_the_parked_one() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id), trackWorkspaceTeardown: teardown => _ = teardown());
            vm.OpenSession("a1");

            vm.ParkWorkspace();
            vm.OpenSession("a2");
            vm.RestoreParkedWorkspace();

            await Assert.That(vm.CurrentWorkspace?.AgentId).IsEqualTo("a2");
            vm.CloseWorkspace();
        });
    }

    /// A session that ended while the window was hidden cannot be reopened; the window comes back
    /// on the launcher, and a later trip does not try again.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_parked_session_that_is_gone_leaves_the_launcher() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var listed = true;
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id),
                originOf: _ => listed ? AgentOrigin.Local : null, trackWorkspaceTeardown: teardown => _ = teardown());
            vm.OpenSession("a1");

            vm.ParkWorkspace();
            listed = false;
            vm.RestoreParkedWorkspace();
            await Assert.That(vm.CurrentWorkspace).IsNull();

            listed = true;
            vm.RestoreParkedWorkspace();
            await Assert.That(vm.CurrentWorkspace).IsNull();
        });
    }

    /// Back and forward walk the launcher and the sessions the user opened, each on the tab it showed.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Back_and_forward_return_to_each_place_on_its_tab() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id), trackWorkspaceTeardown: teardown => _ = teardown());
            await Assert.That(vm.History.CanGoBack).IsFalse();

            vm.OpenSession("a1");
            await ((WorkspaceViewModel)vm.CurrentWorkspace!).ShowTerminalCommand.Execute().ToTask();
            vm.OpenSession("a2");

            await vm.GoBackCommand.Execute().ToTask();
            await Assert.That(vm.CurrentWorkspace?.AgentId).IsEqualTo("a1");
            await Assert.That(((WorkspaceViewModel)vm.CurrentWorkspace!).IsTerminalActive).IsTrue();

            await vm.GoBackCommand.Execute().ToTask();
            await Assert.That(vm.CurrentWorkspace).IsNull();
            await Assert.That(vm.History.CanGoBack).IsFalse();

            await vm.GoForwardCommand.Execute().ToTask();
            await vm.GoForwardCommand.Execute().ToTask();
            await Assert.That(vm.CurrentWorkspace?.AgentId).IsEqualTo("a2");
            await Assert.That(vm.History.CanGoForward).IsFalse();
            vm.CloseWorkspace();
        });
    }

    /// Pages are places too: back from a session opened off a page returns to that page, and from
    /// a work item to the list it was opened from.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Back_and_forward_walk_through_pages() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id), trackWorkspaceTeardown: teardown => _ = teardown(),
                pages: key => new StubPage(key));
            await vm.OpenPageCommand.Execute(PageKey.WorkItems).ToTask();
            await vm.OpenWorkItemCommand.Execute("w1").ToTask();
            vm.OpenSession("a1");

            await vm.GoBackCommand.Execute().ToTask();
            await Assert.That(vm.Page?.Key).IsEqualTo(new PageKey.WorkItem("w1"));
            await vm.GoBackCommand.Execute().ToTask();
            await Assert.That(vm.Page?.Key).IsEqualTo(PageKey.WorkItems);
            await vm.GoBackCommand.Execute().ToTask();
            await Assert.That(vm.Page).IsNull();
            await Assert.That(vm.CurrentWorkspace).IsNull();

            await vm.GoForwardCommand.Execute().ToTask();
            await vm.GoForwardCommand.Execute().ToTask();
            await vm.GoForwardCommand.Execute().ToTask();
            await Assert.That(vm.Page).IsNull();
            await Assert.That(vm.CurrentWorkspace?.AgentId).IsEqualTo("a1");
            vm.CloseWorkspace();
        });
    }

    /// The question chat this machine holds opens beside the page, expanding spreads the page across the main area again,
    /// and New chat forgets the chat, leaving the page without one.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_work_item_opens_beside_its_chat_and_New_chat_forgets_it() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            var mainSessions = new WorkItemMainSessions(new AppStateStore(path));
            mainSessions.Set("w1", "s1");
            using var directory = new FakeAgentDirectory();
            directory.SessionRows["s1"] = ("a1", AgentOrigin.Local);
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id), trackWorkspaceTeardown: teardown => _ = teardown(),
                directory: directory, mainSessions: mainSessions,
                pages: key => key is PageKey.WorkItem { Id: var id }
                    ? new WorkItemPageViewModel(id, new FakeWorkItemPageApi(), directory, TimeProvider.System, new HashSet<string>())
                    : null);

            await vm.OpenWorkItemCommand.Execute("w1").ToTask();
            var page = (WorkItemPageViewModel)vm.Page!;
            await Assert.That(page.Goal).IsEqualTo("Pay in two steps");
            await Assert.That(vm.CurrentWorkspace?.AgentId).IsEqualTo("a1");
            await Assert.That(vm.DockedPage).IsSameReferenceAs(page);
            await Assert.That(vm.ShownPage).IsNull();
            await Assert.That(page.IsDocked).IsTrue();

            await page.ResizeCommand.Execute().ToTask();
            await Assert.That(vm.ShownPage).IsSameReferenceAs(page);
            await Assert.That(page.Expands).IsFalse();
            await page.ResizeCommand.Execute().ToTask();
            await Assert.That(vm.DockedPage).IsSameReferenceAs(page);

            await page.NewChatCommand.Execute().ToTask();
            await Assert.That(mainSessions.Get("w1")).IsNull();
            await Assert.That(page.MainChat).IsNull();
            await Assert.That(vm.ShownPage).IsSameReferenceAs(page);
            vm.CloseWorkspace();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_unlisted_main_chat_opens_once_pinned_unless_the_window_was_hidden(bool hidden) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            var mainSessions = new WorkItemMainSessions(new AppStateStore(path));
            mainSessions.Set("w1", "s1");
            using var directory = new FakeAgentDirectory();
            using var sessions = new FakeServerSessionsService { PinGate = new() };
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id), trackWorkspaceTeardown: teardown => _ = teardown(),
                originOf: _ => null, directory: directory, sessions: sessions, mainSessions: mainSessions,
                pages: key => key is PageKey.WorkItem { Id: var id }
                    ? new WorkItemPageViewModel(id, new FakeWorkItemPageApi(), directory, TimeProvider.System, new HashSet<string>())
                    : null);
            await vm.OpenWorkItemCommand.Execute("w1").ToTask();
            await Assert.That(sessions.PinCalls.Count).IsEqualTo(1);

            if (hidden) vm.ParkWorkspace();
            directory.SessionRows["s1"] = ("a1", AgentOrigin.Local);
            sessions.PinGate!.SetResult(PinOutcome.Pinned);

            await Assert.That(vm.CurrentWorkspace?.AgentId).IsEqualTo(hidden ? null : "a1");
            await Assert.That(sessions.PinnedSessionId).IsEqualTo(hidden ? null : "s1");
            vm.CloseWorkspace();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_main_chat_that_cannot_open_is_not_left_pinned() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            var mainSessions = new WorkItemMainSessions(new AppStateStore(path));
            mainSessions.Set("w1", "s1");
            using var directory = new FakeAgentDirectory();
            using var sessions = new FakeServerSessionsService { PinGate = new() };
            var vm = NewVm(service, originOf: _ => null, remoteWorkspaceFactory: _ => null, directory: directory, sessions: sessions, mainSessions: mainSessions,
                pages: key => key is PageKey.WorkItem { Id: var id }
                    ? new WorkItemPageViewModel(id, new FakeWorkItemPageApi(), directory, TimeProvider.System, new HashSet<string>())
                    : null);
            await vm.OpenWorkItemCommand.Execute("w1").ToTask();

            directory.SessionRows["s1"] = ("a1", AgentOrigin.Remote);
            sessions.PinGate!.SetResult(PinOutcome.Pinned);

            await Assert.That(vm.CurrentWorkspace).IsNull();
            await Assert.That(sessions.PinnedSessionId).IsNull();
        });
    }

    /// New session leaves a work item page for the launcher, even on a page that could start a session itself.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task New_session_leaves_a_work_item_page_for_the_launcher() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var band = new Capacitor.App.ViewModels.NextWork.NextWorkBandViewModel(
                new FakeNextWorkApi { Snapshot = new(NextWorkReadKind.Ready, new(DateTimeOffset.UtcNow, false, false, null, [])) }, TimeProvider.System);
            await band.RefreshAsync();
            using var home = new HomeViewModel(service, new AppStateStore(path), new UnusedLaunchClient(),
                () => Task.FromResult(Array.Empty<string>()), TimeProvider.System) { NextWork = band };
            using var directory = new FakeAgentDirectory();
            var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                workspaceFactory: id => NewWorkspace(service, id), directory: directory, home: home,
                pages: key => key is PageKey.WorkItem { Id: var id }
                    ? new WorkItemPageViewModel(id, new FakeWorkItemPageApi(), directory, TimeProvider.System, new HashSet<string>(), launcher: home)
                    : null);
            await vm.OpenWorkItemCommand.Execute("w1").ToTask();
            await Assert.That(((WorkItemPageViewModel)vm.Page!).CanStartSession).IsTrue();

            await vm.NewSessionCommand.Execute().ToTask();

            await Assert.That(vm.Page).IsNull();
            await Assert.That(vm.CurrentWorkspace).IsNull();
        });
    }

    /// A new navigation after stepping back starts a new branch, as a browser does.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Opening_a_session_after_going_back_drops_forward() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id), trackWorkspaceTeardown: teardown => _ = teardown());
            vm.OpenSession("a1");
            vm.OpenSession("a2");
            await vm.GoBackCommand.Execute().ToTask();
            await Assert.That(vm.History.CanGoForward).IsTrue();

            vm.OpenSession("a3");

            await Assert.That(vm.History.CanGoForward).IsFalse();
            await vm.GoBackCommand.Execute().ToTask();
            await Assert.That(vm.CurrentWorkspace?.AgentId).IsEqualTo("a1");
            vm.CloseWorkspace();
        });
    }

    /// New session records the session it left, so back returns to it from the launcher.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Back_from_new_session_returns_to_the_session_it_left() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id), trackWorkspaceTeardown: teardown => _ = teardown());
            vm.OpenSession("a1");

            await vm.NewSessionCommand.Execute().ToTask();
            await Assert.That(vm.CurrentWorkspace).IsNull();

            await vm.GoBackCommand.Execute().ToTask();
            await Assert.That(vm.CurrentWorkspace?.AgentId).IsEqualTo("a1");
            vm.CloseWorkspace();
        });
    }

    /// A session no lane lists any longer is skipped on the way back, not opened as a dead terminal.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Back_skips_a_session_that_is_gone() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var gone = new HashSet<string>();
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id),
                originOf: id => gone.Contains(id) ? null : AgentOrigin.Local, trackWorkspaceTeardown: teardown => _ = teardown());
            vm.OpenSession("a1");
            vm.OpenSession("a2");
            vm.OpenSession("a3");
            gone.Add("a2");

            await vm.GoBackCommand.Execute().ToTask();

            await Assert.That(vm.CurrentWorkspace?.AgentId).IsEqualTo("a1");
            await vm.GoForwardCommand.Execute().ToTask();
            await Assert.That(vm.CurrentWorkspace?.AgentId).IsEqualTo("a3");
            vm.CloseWorkspace();
        });
    }

    /// An agent that has moved on to another session is not where the entry left: back does not
    /// open the agent's new session in the old one's place.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Back_does_not_open_an_agent_that_moved_on_to_another_session() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            var repo = new RepoIdentity("path:/repos/kcap-cli", "kcap-cli");
            void Hosts(string agentId, string sessionId) => directory.Rows.AddOrUpdate(AgentRow.FromLocal(
                WorkspaceFixtures.Agent(agentId, "claude", true, "/repos/kcap-cli", sessionId: sessionId), repo));
            Hosts("a0", "s0");
            Hosts("a1", "s1");
            Hosts("a2", "s2");
            var service = new FakeDaemonClientService();
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id),
                trackWorkspaceTeardown: teardown => _ = teardown(), directory: directory);
            vm.OpenSession("a0");
            vm.OpenSession("a1");
            vm.OpenSession("a2");
            Hosts("a1", "s9");

            await vm.GoBackCommand.Execute().ToTask();

            await Assert.That(vm.CurrentWorkspace?.AgentId).IsEqualTo("a0");
            vm.CloseWorkspace();
        });
    }

    /// Only the lane back opens on decides: the same agent id hosting another session on another
    /// lane does not turn the entry away.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Back_opens_the_agent_when_only_another_lane_hosts_a_different_session() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            var repo = new RepoIdentity("path:/repos/kcap-cli", "kcap-cli");
            directory.Rows.AddOrUpdate(AgentRow.FromLocal(
                WorkspaceFixtures.Agent("a1", "claude", true, "/repos/kcap-cli", sessionId: "s1"), repo));
            var service = new FakeDaemonClientService();
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id),
                trackWorkspaceTeardown: teardown => _ = teardown(), directory: directory);
            vm.OpenSession("a1");
            vm.OpenSession("a2");
            directory.Rows.AddOrUpdate(AgentRow.FromRemote(new AgentInstanceDto {
                AgentId = "a1", SessionId = "s9", Status = "Running", DaemonName = "work-mac",
            }));

            await vm.GoBackCommand.Execute().ToTask();

            await Assert.That(vm.CurrentWorkspace?.AgentId).IsEqualTo("a1");
            vm.CloseWorkspace();
        });
    }

    /// A swap the app makes on its own replaces where the user is; it adds nothing to go back to.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_close_the_app_makes_records_no_history() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var service = new FakeDaemonClientService();
            var vm = NewVm(service, workspaceFactory: id => NewWorkspace(service, id), trackWorkspaceTeardown: teardown => _ = teardown());
            vm.OpenSession("a1");
            vm.CloseWorkspace();

            await vm.GoBackCommand.Execute().ToTask();

            await Assert.That(vm.CurrentWorkspace).IsNull();
            await Assert.That(vm.History.CanGoBack).IsFalse();
        });
    }
}
