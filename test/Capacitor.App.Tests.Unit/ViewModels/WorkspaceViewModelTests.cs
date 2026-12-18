using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using Avalonia.Threading;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Pages;
using Capacitor.Cli.Core.Plans;
using Capacitor.Cli.Core.WorkItems;
using DynamicData;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Enums;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// WorkspaceViewModel's header projections (Title/RepoLabelText/
/// ShowsTerminalTab), SessionEnded, Chat construction, and Stop routing. WorkspaceViewModel always
/// builds a real TerminalTabViewModel internally, so pushing a matching AgentStatusDto into the
/// shared daemon.Agents cache also drives Terminal's OWN resolve gate -- which reaches
/// Dispatcher.UIThread.InvokeAsync regardless of hasTerminal (both the NoTerminal and the attach
/// branches dispatch). Every test therefore runs through the same RunOnUiAsync nesting
/// TerminalTabViewModelTests uses (DispatchAsync for a live pumped dispatcher, WithImmediateRxScheduler
/// so ObserveOn(RxSchedulers.MainThreadScheduler) applies synchronously) and carries
/// [NotInParallel("AvaloniaSession")] -- see that class's identical header comment.
public class WorkspaceViewModelTests {
    [TempDir] public required TempDir Tmp { get; init; }

    static WorkspaceViewModel Build(
            FakeDaemonClientService daemon, AgentActionService actions, FakeTerminalAttachClientFactory factory,
            FakeTimeProvider time, string agentId = "a1", IPermissionService? permissions = null,
            SessionAccessService? access = null, IPlanArtifactSource? planArtifacts = null, IUrlOpener? opener = null, IPlanSource? plans = null,
            SessionRunActivity? commands = null, IPageContentSource? pageContent = null, bool? webView = null,
            bool inAppPages = true, DesktopUsage? usage = null) =>
        new(agentId, daemon, actions, factory.Factory, () => new FakeTerminalSurface(), time, opener ?? new RecordingOpener(),
            permissions ?? new FakePermissionService(), new FakeWorkContextSource(), new ScriptedLocalControlOps(),
            new NoAttachmentUploader(), access: access, plans: plans, planArtifacts: planArtifacts, commands: commands,
            pageContent: pageContent, pageLinks: webView is null ? null : new PageLinkRouter(() => "https://a.kcap.ai"),
            webView: webView is { } available ? new FixedWebViewAvailability(available) : null, inAppPages: () => inAppPages,
            usage: usage);

    const string Session = "0123456789abcdef0123456789abcdef";

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_start_failure_arriving_after_workspace_teardown_does_not_throw() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var result = new TaskCompletionSource<StartDaemonResult>();
            daemon.StartBehavior = _ => result.Task;
            var vm = Build(daemon, WorkspaceFixtures.NewActions(), new FakeTerminalAttachClientFactory(), new FakeTimeProvider());
            var errors = new List<Exception>();
            using var exceptions = vm.StartDaemonCommand.ThrownExceptions.Subscribe(errors.Add);
            var start = vm.StartDaemonCommand.Execute().ToTask();
            try {
                await Assert.That(daemon.StartDaemonCallCount).IsEqualTo(1);
                await vm.TeardownAsync();
            } finally {
                result.TrySetResult(new StartDaemonResult(false, "start failed"));
            }
            await start;
            await Assert.That(errors).IsEmpty();
            daemon.StatusSubject.OnNext(new(AttachState.Connected, null, null));
        });
    }

    /// The tab exists only while the session has a document, like Pull request with its changes.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_artefacts_tab_appears_with_the_first_document_and_falls_back_to_chat_when_none_remain() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var source = new FakePlanArtifactSource();
            source.Enqueue(Ready(Doc("docs/x-design.md")));
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), new FakeTimeProvider(), planArtifacts: source);
            await Assert.That(vm.ShowsArtefactsTab).IsFalse();

            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: Session));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (vm.Artefacts.PendingReadForTesting ?? Task.CompletedTask);
            await Assert.That(vm.ShowsArtefactsTab).IsTrue();
            await Assert.That(vm.ShowsSurfaceSwitch).IsTrue();

            await vm.ShowArtefactsCommand.Execute();
            await Assert.That(vm.IsArtefactsActive).IsTrue();
            await Assert.That(vm.Artefacts.IsShown).IsTrue();

            source.Enqueue(Ready());
            vm.Artefacts.Refresh();
            await (vm.Artefacts.PendingReadForTesting ?? Task.CompletedTask);
            await Assert.That(vm.ShowsArtefactsTab).IsFalse();
            await Assert.That(vm.ActiveTab).IsEqualTo(WorkspaceTab.Chat);
            await Assert.That(vm.Artefacts.IsShown).IsFalse();
            await vm.TeardownAsync();
        });
    }

    /// A live agent learns its session id after the view is built: the reader starts then, once.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_handoff_outcome_is_read_once_when_the_live_session_id_arrives() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, [HandoffWire.Capability]));
            var asked = new List<string>();
            var ops = new ScriptedLocalControlOps {
                ReadHandoffOutcome = id => {
                    lock (asked) asked.Add(id);
                    return Task.FromResult<Cli.Core.Handoff.HandoffOutcomeDto?>(new("s1", "Old", "done", null, []));
                },
            };
            var time = new FakeTimeProvider();
            var vm = new WorkspaceViewModel("a1", daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()),
                new FakeTerminalAttachClientFactory().Factory, () => new FakeTerminalSurface(), time, new RecordingOpener(),
                new FakePermissionService(), new FakeWorkContextSource(), ops, new NoAttachmentUploader(),
                handoffOutcomes: new HandoffOutcomeReader(daemon, ops, time));

            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: null));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await Assert.That(vm.Chat).IsNotNull();
            await Task.Delay(50);
            await Assert.That(asked).IsEmpty();

            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: Session));
            await WaitUntilAsync(() => vm.Chat!.HandoffOutcome is not null, what: "the outcome");
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: Session));
            await Task.Delay(50);

            await Assert.That(asked.ToArray()).IsEquivalentTo(new[] { Session });
            await vm.TeardownAsync();
        });
    }

    /// The reopened view reads only the other session: the dismissed one is not read at all.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Dismissing_the_handoff_outcome_hides_it_and_a_reopened_view_does_not_show_it_again() {
        await RunOnUiAsync(async () => {
            var path = Tmp.PathTo("app-state.json");
            var daemon = new FakeDaemonClientService();
            daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, [HandoffWire.Capability]));
            var asked = new List<string>();
            var ops = new ScriptedLocalControlOps {
                ReadHandoffOutcome = id => {
                    lock (asked) asked.Add(id);
                    return Task.FromResult<Cli.Core.Handoff.HandoffOutcomeDto?>(Cli.Core.Handoff.HandoffOutcomeDto.Refused("s1", "Old", "source_active"));
                },
            };
            var time = new FakeTimeProvider();
            WorkspaceViewModel Open() => new("a1", daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()),
                new FakeTerminalAttachClientFactory().Factory, () => new FakeTerminalSurface(), time, new RecordingOpener(),
                new FakePermissionService(), new FakeWorkContextSource(), ops, new NoAttachmentUploader(),
                handoffOutcomes: new HandoffOutcomeReader(daemon, ops, time, new HandoffOutcomeDismissals(new AppStateStore(path))));

            var first = Open();
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: Session));
            await (first.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await WaitUntilAsync(() => first.Chat?.HandoffOutcome is not null, what: "the outcome");

            await first.Chat!.HandoffOutcome!.DismissCommand.Execute();
            await WaitUntilAsync(() => first.Chat!.HandoffOutcome is null, what: "the card dismissed");
            await first.TeardownAsync();

            lock (asked) asked.Clear();
            var reopened = Open();
            await (reopened.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await Task.Delay(50);
            await Assert.That(reopened.Chat!.HandoffOutcome).IsNull();

            const string other = "fedcba9876543210fedcba9876543210";
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: other));
            await WaitUntilAsync(() => reopened.Chat!.HandoffOutcome is not null, what: "the other session's outcome");
            await Assert.That(asked.ToArray()).IsEquivalentTo(new[] { other });
            await reopened.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_new_session_id_clears_the_previous_sessions_handoff_outcome() {
        await RunOnUiAsync(async () => {
            const string next = "fedcba9876543210fedcba9876543210";
            var daemon = new FakeDaemonClientService();
            daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, [HandoffWire.Capability]));
            var ops = new ScriptedLocalControlOps {
                ReadHandoffOutcome = id => Task.FromResult<Cli.Core.Handoff.HandoffOutcomeDto?>(
                    id == Session ? new("s1", "Old", "done", null, []) : null),
            };
            var time = new FakeTimeProvider();
            var vm = new WorkspaceViewModel("a1", daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()),
                new FakeTerminalAttachClientFactory().Factory, () => new FakeTerminalSurface(), time, new RecordingOpener(),
                new FakePermissionService(), new FakeWorkContextSource(), ops, new NoAttachmentUploader(),
                handoffOutcomes: new HandoffOutcomeReader(daemon, ops, time));

            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: Session));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await WaitUntilAsync(() => vm.Chat?.HandoffOutcome is not null, what: "the outcome");

            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: next));

            await WaitUntilAsync(() => vm.Chat!.HandoffOutcome is null, what: "the card cleared");
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_empty_session_does_not_flash_the_artefacts_tab_while_loading() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var source = new FakePlanArtifactSource();
            var gate = source.Gate();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), new FakeTimeProvider(), planArtifacts: source);
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: Session));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);

            await Assert.That(vm.Artefacts.IsLoading).IsTrue();
            await Assert.That(vm.ShowsArtefactsTab).IsFalse();

            gate.SetResult(Ready());
            await (vm.Artefacts.PendingReadForTesting ?? Task.CompletedTask);
            await Assert.That(vm.ShowsArtefactsTab).IsFalse();
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_artefacts_tab_stays_while_a_visible_session_reloads() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var source = new FakePlanArtifactSource();
            source.Enqueue(Ready(Doc("docs/x-design.md")));
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), new FakeTimeProvider(), planArtifacts: source);
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: Session));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (vm.Artefacts.PendingReadForTesting ?? Task.CompletedTask);
            await vm.ShowArtefactsCommand.Execute();

            var gate = source.Gate();
            const string next = "fedcba9876543210fedcba9876543210";
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: next));
            await Assert.That(vm.Artefacts.IsLoading).IsTrue();
            await Assert.That(vm.ShowsArtefactsTab).IsTrue();
            await Assert.That(vm.IsArtefactsActive).IsTrue();

            gate.SetResult(Ready());
            // The tab stays while either read is loading, so both must have settled before it can go.
            await Task.WhenAll(vm.Artefacts.PendingReadForTesting ?? Task.CompletedTask, vm.Artefacts.PendingPagesForTesting ?? Task.CompletedTask);
            await Assert.That(vm.ShowsArtefactsTab).IsFalse();
            await Assert.That(vm.ActiveTab).IsEqualTo(WorkspaceTab.Chat);
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Settling_ready_documents_keeps_an_active_artefacts_tab() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var source = new FakePlanArtifactSource();
            source.Enqueue(Ready(Doc("docs/a.md")));
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), new FakeTimeProvider(), planArtifacts: source);
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: Session));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (vm.Artefacts.PendingReadForTesting ?? Task.CompletedTask);
            await vm.ShowArtefactsCommand.Execute();

            var gate = source.Gate();
            const string next = "fedcba9876543210fedcba9876543210";
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: next));
            await Assert.That(vm.IsArtefactsActive).IsTrue();

            gate.SetResult(Ready(Doc("docs/b.md")));
            await (vm.Artefacts.PendingReadForTesting ?? Task.CompletedTask);
            await Assert.That(vm.ShowsArtefactsTab).IsTrue();
            await Assert.That(vm.IsArtefactsActive).IsTrue();
            await Assert.That(vm.Artefacts.Documents.Single().Path).IsEqualTo("docs/b.md");
            await vm.TeardownAsync();
        });
    }

    /// A card's Open: a document goes to the tab, a page to the browser.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_card_opens_a_document_in_the_tab_and_a_page_in_the_browser() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var source = new FakePlanArtifactSource();
            source.Enqueue(Ready(Doc("docs/x-design.md")));
            var opener = new RecordingOpener();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), opener), new FakeTerminalAttachClientFactory(), new FakeTimeProvider(), planArtifacts: source, opener: opener);
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: Session));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (vm.Artefacts.PendingReadForTesting ?? Task.CompletedTask);

            vm.OpenCard(new ToolCard(ToolCardKind.Document, "Declared design doc", "x-design.md", "docs/x-design.md", null, "/repo/x/docs/x-design.md"));
            await Assert.That(vm.ActiveTab).IsEqualTo(WorkspaceTab.Artefacts);
            await Assert.That(vm.Artefacts.Selected!.Path).IsEqualTo("docs/x-design.md");

            vm.OpenCard(new ToolCard(ToolCardKind.Page, "Published page", "Brief", "v1 · Org", "https://x/artefacts/1", null));
            await Assert.That(opener.Opened).IsEquivalentTo(new[] { "https://x/artefacts/1" });
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_document_card_matching_no_row_still_opens_the_tab_when_it_has_documents() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var source = new FakePlanArtifactSource();
            source.Enqueue(Ready(Doc("docs/x-design.md")));
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), new FakeTimeProvider(), planArtifacts: source);
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: Session));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (vm.Artefacts.PendingReadForTesting ?? Task.CompletedTask);

            vm.OpenCard(new ToolCard(ToolCardKind.Document, "Declared plan", "other.md", "docs/other.md", null, "/repo/x/docs/other.md"));
            await Assert.That(vm.ActiveTab).IsEqualTo(WorkspaceTab.Artefacts);
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_document_card_leaves_the_tab_alone_when_it_has_no_documents_only_pages() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var source = new FakePlanArtifactSource();
            source.Enqueue(Ready());
            source.EnqueuePages(new SessionPagesRead(SessionPlansReadKind.Ready,
                [new ArtefactDto("p", "Report", "u1", "org", 1, DateTimeOffset.UnixEpoch, true, null, null, "https://kcap.test/pages/p")]));
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), new FakeTimeProvider(), planArtifacts: source);
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/x", sessionId: Session));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (vm.Artefacts.PendingReadForTesting ?? Task.CompletedTask);

            await (vm.Artefacts.PendingPagesForTesting ?? Task.CompletedTask);
            await Assert.That(vm.Artefacts.HasPages).IsTrue();

            vm.OpenCard(new ToolCard(ToolCardKind.Document, "Declared plan", "other.md", "docs/other.md", null, "/repo/x/docs/other.md"));
            await Assert.That(vm.ActiveTab).IsEqualTo(WorkspaceTab.Chat);
            await vm.TeardownAsync();
        });
    }

    /// A page link on the profile server opens in the viewer from a chat message and from a card;
    /// any other host goes to the browser.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Page_links_from_chat_and_cards_open_in_the_viewer() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var opener = new RecordingOpener();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), opener), new FakeTerminalAttachClientFactory(),
                new FakeTimeProvider(), planArtifacts: new FakePlanArtifactSource(), opener: opener, pageContent: new FakePageContentSource(), webView: true);
            daemon.Agents.AddOrUpdate(Agent("a1", "cursor", hasTerminal: false, sessionId: Session) with { TranscriptFormat = TranscriptFormats.Envelopes });
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await ArtefactReadsSettledAsync(vm);

            await vm.Chat!.OpenLinkCommand.Execute("https://a.kcap.ai/pages/pg-chat");
            await Assert.That(vm.Artefacts.PageViewer!.ArtefactId).IsEqualTo("pg-chat");
            await Assert.That(vm.ActiveTab).IsEqualTo(WorkspaceTab.Artefacts);

            vm.OpenCard(new ToolCard(ToolCardKind.Page, "Published page", "Brief", "v1 · Org", "https://a.kcap.ai/artefacts/pg-card", null));
            await Assert.That(vm.Artefacts.PageViewer!.ArtefactId).IsEqualTo("pg-card");

            vm.OpenCard(new ToolCard(ToolCardKind.Page, "Published page", "Brief", "v1 · Org", "https://evil.test/pages/pg-card", null));
            await vm.Chat.OpenLinkCommand.Execute("https://evil.test/pages/pg-chat");
            await Assert.That(opener.Opened).IsEquivalentTo(new[] { "https://evil.test/pages/pg-card", "https://evil.test/pages/pg-chat" });
            await Assert.That(vm.Artefacts.PageViewer!.ArtefactId).IsEqualTo("pg-card");
            await (vm.Artefacts.PendingPageLoadForTesting ?? Task.CompletedTask);
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Without_a_webview_a_chat_page_link_opens_the_browser_and_reads_nothing() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var opener = new RecordingOpener();
            var content = new FakePageContentSource();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), opener), new FakeTerminalAttachClientFactory(),
                new FakeTimeProvider(), planArtifacts: new FakePlanArtifactSource(), opener: opener, pageContent: content, webView: false);
            daemon.Agents.AddOrUpdate(Agent("a1", "cursor", hasTerminal: false, sessionId: Session) with { TranscriptFormat = TranscriptFormats.Envelopes });
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await ArtefactReadsSettledAsync(vm);

            await vm.Chat!.OpenLinkCommand.Execute("https://a.kcap.ai/pages/pg-chat");

            await Assert.That(opener.Opened).IsEquivalentTo(new[] { "https://a.kcap.ai/pages/pg-chat" });
            await Assert.That(vm.Artefacts.PageViewer).IsNull();
            await Assert.That(content.ContentRequested).IsEmpty();
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task With_the_switch_off_chat_and_card_page_links_open_the_browser_and_read_nothing() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var opener = new RecordingOpener();
            var content = new FakePageContentSource();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), opener), new FakeTerminalAttachClientFactory(),
                new FakeTimeProvider(), planArtifacts: new FakePlanArtifactSource(), opener: opener, pageContent: content, webView: true,
                inAppPages: false);
            daemon.Agents.AddOrUpdate(Agent("a1", "cursor", hasTerminal: false, sessionId: Session) with { TranscriptFormat = TranscriptFormats.Envelopes });
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await ArtefactReadsSettledAsync(vm);

            await vm.Chat!.OpenLinkCommand.Execute("https://a.kcap.ai/pages/pg-chat");
            vm.OpenCard(new ToolCard(ToolCardKind.Page, "Published page", "Brief", "v1 · Org", "https://a.kcap.ai/artefacts/pg-card", null));

            await Assert.That(opener.Opened).IsEquivalentTo(new[] { "https://a.kcap.ai/pages/pg-chat", "https://a.kcap.ai/artefacts/pg-card" });
            await Assert.That(vm.Artefacts.PageViewer).IsNull();
            await Assert.That(content.ContentRequested).IsEmpty();
            await vm.TeardownAsync();
        });
    }

    /// The tab stays while a page is open, even for a session that lists nothing.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_open_page_keeps_the_tab_shown() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(),
                new FakeTimeProvider(), planArtifacts: new FakePlanArtifactSource(), pageContent: new FakePageContentSource(), webView: true);
            daemon.Agents.AddOrUpdate(Agent("a1", "cursor", hasTerminal: false, sessionId: Session) with { TranscriptFormat = TranscriptFormats.Envelopes });
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await ArtefactReadsSettledAsync(vm);
            await Assert.That(vm.ShowsArtefactsTab).IsFalse();

            await vm.Chat!.OpenLinkCommand.Execute("https://a.kcap.ai/pages/pg-chat");

            await Assert.That(vm.ShowsArtefactsTab).IsTrue();
            await Assert.That(vm.ActiveTab).IsEqualTo(WorkspaceTab.Artefacts);
            await (vm.Artefacts.PendingPageLoadForTesting ?? Task.CompletedTask);
            await vm.TeardownAsync();
        });
    }

    static async Task ArtefactReadsSettledAsync(WorkspaceViewModel vm) {
        await (vm.Artefacts.PendingReadForTesting ?? Task.CompletedTask);
        await (vm.Artefacts.PendingPagesForTesting ?? Task.CompletedTask);
    }

    static FakeServerLane ConnectedLane() {
        var lane = new FakeServerLane();
        lane.StatusSubject.OnNext(new ServerLaneStatus(ServerLaneState.Connected, Subject: "u1", Epoch: 1));
        return lane;
    }

    static AgentActionService NewActions(
            ScriptedLocalControlOps ops, RecordingNotifier notifier, RecordingOpener opener,
            Func<string, Task<bool>>? confirmForceStop = null) =>
        new(ops, notifier, opener, new ReplaySubject<DaemonStatusDto>(1), CancellationToken.None,
            confirmForceStop ?? NeverConfirm.Confirm);

    /// A starting launch can be cancelled from its workspace: Stop shows before the daemon reports the
    /// agent, and reads the pending row's kind, so only a protected launch asks to force.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments("agent", false)]
    [Arguments("review", true)]
    public async Task Stop_reaches_a_launch_that_is_still_starting(string kind, bool forced) {
        await RunOnUiAsync(async () => {
            var ops       = new ScriptedLocalControlOps();
            var confirmer = new RecordingConfirmer();
            if (forced) confirmer.Queue(true);
            var actions   = NewActions(ops, new RecordingNotifier(), new RecordingOpener(), confirmForceStop: confirmer.Confirm);
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate(AgentRow.FromPending(
                new PendingLaunchDto("a1", "claude", "/repo/myproj", "Fix the flaky test", DateTime.UtcNow, "spawned", kind),
                new RepoIdentity("path:/repo/myproj", "myproj")));
            var vm = new WorkspaceViewModel("a1", new FakeDaemonClientService(), actions, new FakeTerminalAttachClientFactory().Factory,
                () => new FakeTerminalSurface(), new FakeTimeProvider(), new RecordingOpener(), new FakePermissionService(),
                new FakeWorkContextSource(), new ScriptedLocalControlOps(), new NoAttachmentUploader(), directory: directory);

            await Assert.That(vm.HasAgent).IsFalse();
            await Assert.That(vm.ShowsStop).IsTrue();
            await Assert.That(await vm.StopCommand.CanExecute.FirstAsync()).IsTrue();

            ops.QueueStop(new StopAgentResult(true, "stopped", null));
            await vm.StopCommand.Execute();

            await WaitUntilAsync(() => ops.StopCalls >= 1, what: "stop issued for the starting launch");
            await Assert.That(confirmer.Prompted.Count).IsEqualTo(forced ? 1 : 0);
            await Assert.That(ops.StopPayloads).IsEquivalentTo([("a1", forced)], CollectionOrdering.Matching);
            await vm.TeardownAsync();
        });
    }

    /// The daemon's row for an attached agent, which it steers rather than hosts: the stop disconnects steering through
    /// the daemon's own stop, which takes it without a force, so nothing asks to confirm stranding a flow, and there is
    /// no terminal to show.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_local_attached_agents_stop_reads_as_disconnecting_steering() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var ops = new ScriptedLocalControlOps();
            var vm = new WorkspaceViewModel("mod-1", daemon, NewActions(ops, new RecordingNotifier(), new RecordingOpener()),
                new FakeTerminalAttachClientFactory().Factory, () => new FakeTerminalSurface(), new FakeTimeProvider(), new RecordingOpener(),
                new FakePermissionService(), new FakeWorkContextSource(), ops, new NoAttachmentUploader());
            daemon.Agents.AddOrUpdate(Agent("mod-1", "claude", hasTerminal: false, kind: "attached", sessionId: Session));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);

            await Assert.That(vm.StopLabel).IsEqualTo("Disconnect steering");
            await Assert.That(vm.RepoLabelText).IsEqualTo("Steered session");
            await Assert.That(vm.ShowsTerminalTab).IsFalse();

            ops.QueueStop(new StopAgentResult(true, "stopped", null));
            await vm.StopCommand.Execute();
            await WaitUntilAsync(() => ops.StopCalls >= 1, what: "the stop");
            await Assert.That(ops.StopPayloads).IsEquivalentTo([("mod-1", false)], CollectionOrdering.Matching);
            await vm.TeardownAsync();
        });
    }

    /// Between the launch being accepted and the daemon publishing the agent, the header reads the
    /// directory's pending row, so the workspace never opens as a blank shell.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_pending_row_fills_the_header_until_the_dto_arrives() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var actions = NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener());
            var factory = new FakeTerminalAttachClientFactory();
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate(AgentRow.FromPending(
                new PendingLaunchDto("a1", "claude", "/repo/myproj", "Fix the flaky test", DateTime.UtcNow, "spawned"),
                new RepoIdentity("path:/repo/myproj", "myproj")));
            var vm = new WorkspaceViewModel("a1", daemon, actions, factory.Factory, () => new FakeTerminalSurface(), new FakeTimeProvider(),
                new RecordingOpener(), new FakePermissionService(), new FakeWorkContextSource(), new ScriptedLocalControlOps(), new NoAttachmentUploader(), directory: directory);

            await Assert.That(vm.IsStarting).IsTrue();
            await Assert.That(vm.Title).IsEqualTo("Fix the flaky test");
            await Assert.That(vm.RepoLabelText).IsEqualTo("myproj");
            await Assert.That(vm.StartingText).IsEqualTo("Starting Claude Code · Process started");

            directory.Rows.AddOrUpdate(AgentRow.FromPending(
                new PendingLaunchDto("a1", "claude", "/repo/myproj", "Fix the flaky test", DateTime.UtcNow, "session_created"),
                new RepoIdentity("path:/repo/myproj", "myproj")));
            await Assert.That(vm.StartingText).IsEqualTo("Starting Claude Code · Session created");

            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/myproj"));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await Assert.That(vm.IsStarting).IsFalse();
            await Assert.That(vm.Title).IsEqualTo("myproj");
            await vm.TeardownAsync();
        });
    }

    /// A workspace over an agent nothing reports is not starting: the placeholder text belongs to
    /// a launch in flight, never to an unknown id.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_unknown_agent_is_not_starting() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var actions = NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener());
            var factory = new FakeTerminalAttachClientFactory();
            using var directory = new FakeAgentDirectory();
            var vm = new WorkspaceViewModel("a1", daemon, actions, factory.Factory, () => new FakeTerminalSurface(), new FakeTimeProvider(),
                new RecordingOpener(), new FakePermissionService(), new FakeWorkContextSource(), new ScriptedLocalControlOps(), new NoAttachmentUploader(), directory: directory);

            await Assert.That(vm.IsStarting).IsFalse();
            await Assert.That(vm.StartingText).IsEqualTo("");
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Title_and_repo_label_project_from_the_pushed_dto() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var actions = NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener());
            var factory = new FakeTerminalAttachClientFactory();
            var vm = Build(daemon, actions, factory, new FakeTimeProvider(), agentId: "a1");

            // Before any dto: placeholders, never a crash on the null-dto default path.
            await Assert.That(vm.RepoLabelText).IsEqualTo("—");
            await Assert.That(vm.ShowsTerminalTab).IsFalse();

            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/myproj", model: "sonnet"));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);

            await Assert.That(vm.Title).IsEqualTo("myproj");
            await Assert.That(vm.RepoLabelText).IsEqualTo("myproj");
            await Assert.That(vm.ShowsTerminalTab).IsTrue();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task SessionEnded_flips_on_cache_removal_and_the_header_stays_frozen() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var actions = NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener());
            var factory = new FakeTerminalAttachClientFactory();
            var vm = Build(daemon, actions, factory, new FakeTimeProvider(), agentId: "a1");

            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/myproj"));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await Assert.That(vm.SessionEnded).IsFalse();

            daemon.Agents.Remove("a1");

            await Assert.That(vm.SessionEnded).IsTrue();
            // The header keeps identifying the session that just ended rather than reverting to
            // a blanked placeholder -- a frozen last-known snapshot.
            await Assert.That(vm.Title).IsEqualTo("myproj");
            await Assert.That(vm.ShowsTerminalTab).IsTrue();
            await Assert.That(await vm.StopCommand.CanExecute.FirstAsync()).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task SessionEnded_and_Stop_disable_when_status_becomes_Completed_or_Failed() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var actions = NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener());
            var factory = new FakeTerminalAttachClientFactory();
            var vm = Build(daemon, actions, factory, new FakeTimeProvider(), agentId: "a1");

            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/myproj") with { Status = "Running" });
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await Assert.That(await vm.StopCommand.CanExecute.FirstAsync()).IsTrue();

            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/myproj") with { Status = "Completed" });
            await Assert.That(vm.SessionEnded).IsTrue();
            await Assert.That(await vm.StopCommand.CanExecute.FirstAsync()).IsFalse();
            await Assert.That(vm.Terminal.State.Phase).IsEqualTo(TerminalSessionPhase.SessionEnded);
            await Assert.That(vm.Terminal.CanAcceptText).IsFalse();
            await Assert.That(vm.Title).IsEqualTo("myproj");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Stop_routes_through_agent_action_service_with_the_dtos_kind() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var ops = new ScriptedLocalControlOps();
            var notifier = new RecordingNotifier();
            var confirmer = new RecordingConfirmer();
            var actions = NewActions(ops, notifier, new RecordingOpener(), confirmForceStop: confirmer.Confirm);
            var factory = new FakeTerminalAttachClientFactory();
            var vm = Build(daemon, actions, factory, new FakeTimeProvider(), agentId: "a1");

            // "review" is a PROTECTED kind (AgentActionService.IsProtectedKind: anything but
            // exactly "agent"). Only reaching the confirm-then-force seam proves StopCommand read
            // the DTO's OWN kind rather than some fixed default -- StopPayloads alone can't show
            // this, since the wire call never carries kind, only the force bool the confirm
            // decision produces.
            daemon.Agents.AddOrUpdate(Agent("a1", "codex", hasTerminal: true, kind: "review"));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);

            confirmer.Queue(true);
            ops.QueueStop(new StopAgentResult(true, "stopped", null));
            await vm.StopCommand.Execute();

            await WaitUntilAsync(() => ops.StopCalls >= 1, what: "stop issued after confirm");
            await Assert.That(confirmer.Prompted.Count).IsEqualTo(1);
            await Assert.That(ops.StopPayloads).IsEquivalentTo([("a1", true)], CollectionOrdering.Matching);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Chat_is_the_default_tab_and_the_switch_commands_flip_it() {
        await RunOnUiAsync(async () => {
            var vm = Build(new FakeDaemonClientService(), NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), new FakeTimeProvider());

            await Assert.That(vm.ActiveTab).IsEqualTo(WorkspaceTab.Chat);
            await Assert.That(vm.IsChatActive).IsTrue();
            await Assert.That(vm.IsTerminalActive).IsFalse();

            await vm.ShowTerminalCommand.Execute();
            await Assert.That(vm.IsTerminalActive).IsTrue();
            await vm.ShowChatCommand.Execute();
            await Assert.That(vm.IsChatActive).IsTrue();
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Switching_tabs_reports_the_tab_and_choosing_the_active_one_sends_nothing() {
        await RunOnUiAsync(async () => {
            using var probe = new UsageProbe();
            var vm = Build(new FakeDaemonClientService(), NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()),
                new FakeTerminalAttachClientFactory(), new FakeTimeProvider(), usage: probe.Usage);

            await vm.ShowChatCommand.Execute();
            await vm.ShowTerminalCommand.Execute();
            await vm.ShowTerminalCommand.Execute();
            await vm.ShowChatCommand.Execute();

            await Assert.That(probe.Values("tab_viewed", "tab")).IsEquivalentTo(["terminal", "chat"], CollectionOrdering.Matching);
            await Assert.That(probe.Values("tab_viewed", "origin")).IsEquivalentTo(["this_machine", "this_machine"]);
            await vm.TeardownAsync();
        });
    }

    /// The app moves the tab itself when it restores a hidden window or follows a session to another lane.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_programmatic_tab_change_sends_nothing() {
        await RunOnUiAsync(async () => {
            using var probe = new UsageProbe();
            var vm = Build(new FakeDaemonClientService(), NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()),
                new FakeTerminalAttachClientFactory(), new FakeTimeProvider(), usage: probe.Usage);

            vm.ShowTerminal();

            await Assert.That(vm.IsTerminalActive).IsTrue();
            await Assert.That(probe.Sent("tab_viewed")).IsEmpty();
            await vm.TeardownAsync();
        });
    }

    /// One banner at a time: none over the chat, which shows its own; the daemon's notice over the
    /// terminal's, since a down daemon is the cause of any terminal state; the terminal's once it is back.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_banner_shows_one_notice_and_the_daemon_outranks_the_terminal() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var attach = new FakeTerminalAttachClientFactory();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), attach, new FakeTimeProvider());
            daemon.StatusSubject.OnNext(new(AttachState.Connected, null, null));
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await vm.ShowTerminalCommand.Execute();
            attach.Created[^1].Result.SetResult(new AttachOutcome.Detached());
            await vm.Terminal.CurrentRunForTesting!;
            Dispatcher.UIThread.RunJobs();
            await Assert.That(vm.BannerNotice?.Title).IsEqualTo("Detached from the terminal");

            daemon.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));
            Dispatcher.UIThread.RunJobs();
            await Assert.That(vm.BannerNotice?.Title).IsEqualTo("The daemon isn’t running");

            await vm.ShowChatCommand.Execute();
            await Assert.That(vm.HasBannerNotice).IsFalse();

            await vm.ShowTerminalCommand.Execute();
            daemon.StatusSubject.OnNext(new(AttachState.Connected, null, null));
            Dispatcher.UIThread.RunJobs();
            await Assert.That(vm.BannerNotice?.Title).IsEqualTo("Detached from the terminal");

            await vm.TeardownAsync();
        });
    }

    /// A resume brings an agent back under its id after its row ended or vanished, and an interrupted
    /// agent can still be stopped, so neither leaves the workspace latched as ended.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_resume_row_clears_an_ended_session() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), new FakeTimeProvider());

            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with { Status = "Failed" });
            await Assert.That(vm.SessionEnded).IsTrue();
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with { Status = "Interrupted" });
            await Assert.That(vm.SessionEnded).IsFalse();

            daemon.Agents.RemoveKey("a1");
            await Assert.That(vm.SessionEnded).IsTrue();
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with { Status = "Resuming" });
            await Assert.That(vm.SessionEnded).IsFalse();

            // A reconnect can skip the intermediate rows and land straight on a live one.
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with { Status = "Failed" });
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true));
            await Assert.That(vm.SessionEnded).IsFalse();

            await vm.TeardownAsync();
        });
    }

    /// A resume row from an entry that never recorded the runtime's metadata cannot choose the reader or
    /// the input channel, and the chat is built only once, so it waits for a row that can.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Chat_waits_past_a_resume_row_that_carries_no_runtime_metadata() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), new FakeTimeProvider());

            daemon.Agents.AddOrUpdate(Agent("a1", "cursor", hasTerminal: null) with { Status = "Resuming" });
            await Assert.That(vm.Chat).IsNull();

            daemon.Agents.AddOrUpdate(Agent("a1", "cursor", hasTerminal: false) with { TranscriptFormat = TranscriptFormats.Envelopes });
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await Assert.That(vm.Chat).IsNotNull();
            await Assert.That(vm.Chat!.Phase).IsEqualTo(ChatTabPhase.Waiting);

            await vm.TeardownAsync();
        });
    }

    /// An interrupted row can stay for the ledger's whole retention, so it is not held back.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Chat_is_built_for_an_interrupted_row_without_runtime_metadata() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), new FakeTimeProvider());

            daemon.Agents.AddOrUpdate(Agent("a1", "cursor", hasTerminal: null) with { Status = "Interrupted" });
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);

            await Assert.That(vm.Chat).IsNotNull();
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Chat_is_built_on_the_first_dto_of_any_vendor_with_the_reader_the_format_names() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), new FakeTimeProvider());
            await Assert.That(vm.Chat).IsNull();

            daemon.Agents.AddOrUpdate(Agent("a1", "pi", hasTerminal: false) with { TranscriptFormat = TranscriptFormats.Envelopes });
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await Assert.That(vm.Chat).IsNotNull();
            await Assert.That(vm.Chat!.Phase).IsEqualTo(ChatTabPhase.Waiting); // journal reader, no path yet
            await Assert.That(vm.ShowsTerminalTab).IsFalse();

            var chat = vm.Chat;
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true));
            await Assert.That(vm.Chat).IsSameReferenceAs(chat); // built once

            await vm.TeardownAsync();
            await Assert.That(chat.PendingReadForTesting!).IsNull();
        });
    }

    /// The daemon's journal holds a session's agents together, so a subagent's chat is read out of its parent's file.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_subagent_in_the_daemons_journal_has_a_row_and_opens_on_what_it_did() {
        await RunOnUiAsync(async () => {
            var path = Tmp.CreateFile("j.jsonl", [
                EnvelopeJournalFormat.Write(new AcpEventEnvelope(Kind: AcpEventKind.UserMessage, Text: "count the files")),
                EnvelopeJournalFormat.Write(new AcpEventEnvelope(Kind: AcpEventKind.SubagentStarted, AgentId: "s1", AgentType: "counter", TimestampIso: "2026-10-21T09:00:00Z")),
                EnvelopeJournalFormat.Write(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "three files", AgentId: "s1")),
                EnvelopeJournalFormat.Write(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "it found three")),
                EnvelopeJournalFormat.Write(new AcpEventEnvelope(Kind: AcpEventKind.SubagentCompleted, AgentId: "s1", TimestampIso: "2026-10-21T09:00:05Z")),
            ]);
            var daemon = new FakeDaemonClientService();
            var time = new FakeTimeProvider();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), time);
            daemon.Agents.AddOrUpdate(Agent("a1", "codex", hasTerminal: false, sessionId: Session) with { TranscriptPath = path, TranscriptFormat = TranscriptFormats.Envelopes });
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (vm.Chat!.PendingReadForTesting ?? Task.CompletedTask);

            await Assert.That(vm.Chat.Items.OfType<AssistantTextItem>().Select(i => i.Text)).IsEquivalentTo(["it found three"]);
            var row = vm.WorkContext.Subagents.Single();
            await Assert.That(row.Name).IsEqualTo("counter");
            await Assert.That(row.State).IsEqualTo(RunState.Done);

            vm.WorkContext.OpenRunCommand.Execute(row).Subscribe();
            await Assert.That(vm.Subagent).IsNotNull();
            time.Advance(ChatTabViewModel.PollInterval);
            await (vm.Subagent!.Chat.PendingReadForTesting ?? Task.CompletedTask);

            await Assert.That(vm.Subagent.Chat.Items.OfType<AssistantTextItem>().Select(i => i.Text)).IsEquivalentTo(["three files"]);
            await Assert.That(vm.Subagent.Chat.Items.OfType<UserTurnItem>()).IsEmpty();
            await vm.TeardownAsync();
        });
    }

    /// The daemon heads the journal again for each vendor process, and a subagent goes with the process it ran in.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_subagent_left_running_by_a_process_that_was_replaced_reads_as_stopped() {
        await RunOnUiAsync(async () => {
            var path = Tmp.CreateFile("j.jsonl", [
                EnvelopeJournalFormat.Write(new AcpEventEnvelope(Kind: AcpEventKind.SessionStarted, TimestampIso: "2026-10-21T08:59:00Z")),
                EnvelopeJournalFormat.Write(new AcpEventEnvelope(Kind: AcpEventKind.SubagentStarted, AgentId: "s1", AgentType: "first", TimestampIso: "2026-10-21T09:00:00Z")),
                EnvelopeJournalFormat.Write(new AcpEventEnvelope(Kind: AcpEventKind.SessionStarted, TimestampIso: "2026-10-21T10:00:00Z")),
                EnvelopeJournalFormat.Write(new AcpEventEnvelope(Kind: AcpEventKind.SubagentStarted, AgentId: "s2", AgentType: "second", TimestampIso: "2026-10-21T10:01:00Z")),
            ]);
            var daemon = new FakeDaemonClientService();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), new FakeTimeProvider());
            daemon.Agents.AddOrUpdate(Agent("a1", "codex", hasTerminal: false, sessionId: Session) with { TranscriptPath = path, TranscriptFormat = TranscriptFormats.Envelopes });
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (vm.Chat!.PendingReadForTesting ?? Task.CompletedTask);

            await Assert.That(vm.WorkContext.Subagents.Select(r => $"{r.Name} {r.State}")).IsEquivalentTo(["first Stopped", "second Running"]);
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Null_format_non_pty_dto_is_the_older_daemon_and_a_vendor_pty_dto_takes_the_vendor_reader() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var older = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), new FakeTimeProvider());
            daemon.Agents.AddOrUpdate(Agent("a1", "gemini", hasTerminal: false));
            await (older.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await Assert.That(older.Chat!.Phase).IsEqualTo(ChatTabPhase.Unavailable);
            await Assert.That(older.Chat.PhaseNote).IsEqualTo("Update the daemon to view this session");
            await older.TeardownAsync();

            var daemon2 = new FakeDaemonClientService();
            var pty = Build(daemon2, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), new FakeTimeProvider(), agentId: "a2");
            daemon2.Agents.AddOrUpdate(Agent("a2", "claude", hasTerminal: true) with { TranscriptFormat = TranscriptFormats.Vendor });
            await (pty.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await Assert.That(pty.Chat!.Phase).IsEqualTo(ChatTabPhase.Waiting);
            await Assert.That(pty.ShowsTerminalTab).IsTrue();
            await pty.TeardownAsync();
        });
    }

    /// A session the daemon never reports a PTY for still gets a chat pane, and that pane's card
    /// pipeline is live — the NEEDS YOU cards of a hosted agent have nowhere else to render.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_session_without_a_terminal_still_hosts_its_pending_cards() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            using var permissions = new FakePermissionService();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()),
                new FakeTerminalAttachClientFactory(), new FakeTimeProvider(), permissions: permissions);

            daemon.Agents.AddOrUpdate(Agent("a1", "gemini", hasTerminal: false));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await Assert.That(vm.ShowsTerminalTab).IsFalse();
            await Assert.That(vm.Chat).IsNotNull();

            permissions.Add(PermissionEntries.Entry(agentId: "a1"));
            await Assert.That(vm.Chat!.PendingCards.Count).IsEqualTo(1);
            await Assert.That(vm.Chat.HasPendingCards).IsTrue();

            await vm.TeardownAsync();
        });
    }

    /// An ACP-hosted local agent's question arrives only over the server lane, in its session's
    /// chat group, so the local workspace has to hold that session's lease too.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_dto_carrying_a_session_id_joins_that_sessions_server_group() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var lane = ConnectedLane();
            using var access = new SessionAccessService(lane, new FakeTimeProvider());
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()),
                new FakeTerminalAttachClientFactory(), new FakeTimeProvider(), access: access);

            // No session id yet, so nothing to join.
            await Assert.That(lane.AccessWatches).IsEmpty();

            daemon.Agents.AddOrUpdate(Agent("a1", "gemini", hasTerminal: false, sessionId: "s1"));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);

            await WaitUntilAsync(() => lane.ChatSubscribes.Contains("s1"), what: "the chat join");
            await Assert.That(lane.AccessWatches).Contains("s1");

            await vm.TeardownAsync();
            await WaitUntilAsync(() => lane.ChatUnsubscribes.Contains("s1"), what: "released on teardown");
        });
    }

    /// A local daemon on another server holds another server's sessions, and this id names a
    /// different session there. The workspace joins nothing until the daemon is on the app's own
    /// server — joining would put that other session's prompts in this pane.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task No_session_group_is_joined_while_the_local_daemon_is_on_another_server() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var lane = ConnectedLane();
            using var access = new SessionAccessService(lane, new FakeTimeProvider());
            using var onAppServer = new BehaviorSubject<bool>(false);
            var vm = new WorkspaceViewModel(
                "a1", daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()),
                new FakeTerminalAttachClientFactory().Factory, () => new FakeTerminalSurface(), new FakeTimeProvider(),
                new RecordingOpener(), new FakePermissionService(), new FakeWorkContextSource(), new ScriptedLocalControlOps(),
                new NoAttachmentUploader(), access: access, localDaemonOnAppServer: onAppServer);

            daemon.Agents.AddOrUpdate(Agent("a1", "gemini", hasTerminal: false, sessionId: "s1"));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await Task.Delay(100); // the join, were it not scoped, lands here

            await Assert.That(lane.AccessWatches).IsEmpty();

            onAppServer.OnNext(true);

            await WaitUntilAsync(() => lane.ChatSubscribes.Contains("s1"), what: "the join once the daemon is on the app's server");
            await vm.TeardownAsync();
        });
    }

    /// A local agent the server never registered is refused the watch. Nothing in the workspace
    /// reads that verdict, so the pane looks exactly as it does with no server lane at all.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_denied_watch_leaves_the_local_workspace_unchanged() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var lane = ConnectedLane();
            lane.AccessWatchHandler = _ => Task.FromResult(HubCallOutcome.Denied("Session not visible to caller"));
            using var access = new SessionAccessService(lane, new FakeTimeProvider());
            using var permissions = new FakePermissionService();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()),
                new FakeTerminalAttachClientFactory(), new FakeTimeProvider(), permissions: permissions, access: access);

            daemon.Agents.AddOrUpdate(Agent("a1", "gemini", hasTerminal: false, repoPath: "/repo/myproj", sessionId: "s1"));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await WaitUntilAsync(() => lane.AccessWatches.Contains("s1"), what: "the watch");

            await Assert.That(vm.Chat).IsNotNull();
            await Assert.That(vm.Title).IsEqualTo("myproj");
            await Assert.That(vm.SessionEnded).IsFalse();
            await Assert.That(lane.ChatSubscribes).IsEmpty();

            permissions.Add(PermissionEntries.Entry(agentId: "a1"));
            await Assert.That(vm.Chat!.PendingCards.Count).IsEqualTo(1);

            await vm.TeardownAsync();
        });
    }

    /// The subtitle names the checkout under the repository. The main checkout reads as the rail
    /// labels it; an older daemon's null worktree keeps the repository alone; a snapshot reviewer
    /// names the checkout it borrowed, not the copy it runs in.
    [Test]
    public async Task The_checkout_label_names_the_worktree_under_the_repository() {
        var owned = Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/myproj",
            worktreePath: "/repo/myproj/.capacitor/worktrees/agent-6da2", workLocation: "owned");

        await Assert.That(WorkspaceViewModel.CheckoutLabelFor(owned)).IsEqualTo("myproj / agent-6da2");
        await Assert.That(WorkspaceViewModel.CheckoutLabelFor(owned with { WorktreePath = "/repo/myproj" }))
            .IsEqualTo("myproj / main checkout");
        await Assert.That(WorkspaceViewModel.CheckoutLabelFor(owned with { WorktreePath = null, WorkLocation = null }))
            .IsEqualTo("myproj");
        await Assert.That(WorkspaceViewModel.CheckoutLabelFor(owned with {
                WorktreePath = "/snapshots/borrowed-1", WorkLocation = "borrowed",
                BorrowedFrom = "/repo/myproj/.capacitor/worktrees/agent-6da2" }))
            .IsEqualTo("myproj / agent-6da2 · borrowed");
        await Assert.That(WorkspaceViewModel.CheckoutLabelFor(null)).IsEqualTo("—");
    }

    /// Pins the header for a titled session on a borrowed checkout: the title line is the
    /// session's own title, and the subtitle names the repository and the borrowed worktree.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_header_shows_the_session_title_over_the_borrowed_worktree() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var actions = NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener());
            var vm = Build(daemon, actions, new FakeTerminalAttachClientFactory(), new FakeTimeProvider(), agentId: "r1");

            daemon.Agents.AddOrUpdate(
                Agent("r1", "codex", hasTerminal: true, repoPath: "/repo/myproj", kind: "review-flow",
                        worktreePath: "/repo/myproj/.capacitor/worktrees/agent-6da2", workLocation: "borrowed",
                        borrowedFrom: "/repo/myproj/.capacitor/worktrees/agent-6da2")
                    with { Title = "Review this PR" });
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);

            await Assert.That(vm.Title).IsEqualTo("Review this PR");
            await Assert.That(vm.RepoLabelText).IsEqualTo("myproj / agent-6da2 · borrowed");
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task WorkContext_is_fed_by_the_same_presence_and_torn_down_with_the_workspace() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var source = new FakeWorkContextSource();
            var factory = new FakeTerminalAttachClientFactory();
            var vm = new WorkspaceViewModel("a1", daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()),
                factory.Factory, () => new FakeTerminalSurface(), new FakeTimeProvider(), new RecordingOpener(), new FakePermissionService(), source,
                new ScriptedLocalControlOps(), new NoAttachmentUploader());
            await Assert.That(vm.WorkContext.Phase).IsEqualTo(WorkContextPhase.WaitingForSession);

            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/myproj", sessionId: "0123456789abcdef0123456789abcdef"));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (vm.WorkContext.PendingReadForTesting ?? Task.CompletedTask);

            await Assert.That(vm.WorkContext.Repository).IsEqualTo("myproj");
            await Assert.That(source.Requested).IsEquivalentTo(new[] { "0123456789abcdef0123456789abcdef" });

            await vm.TeardownAsync();
            source.Default = WorkContextRead.Of(WorkContextReadKind.Ready);
            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/myproj", sessionId: "ffffffffffffffffffffffffffffffff"));
            await Assert.That(source.Requested.Count).IsEqualTo(1);
        });
    }

    const string AgentCallLine = """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"toolu_A","name":"Agent","input":{"description":"Map desktop chat UI surfaces","prompt":"go","subagent_type":"Explore"}}]}}""";

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_chat_and_the_pane_share_one_subagent_tracker() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), new FakeTimeProvider());
            var path = Tmp.CreateFile("t.jsonl", [AgentCallLine, AgentLaunchLine]);

            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with { TranscriptPath = path });
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (vm.Chat!.PendingReadForTesting ?? Task.CompletedTask);

            await Assert.That(vm.WorkContext.HasSubagents).IsTrue();
            await Assert.That(vm.WorkContext.SubagentsHeader).IsEqualTo("1 running");
            await Assert.That(vm.WorkContext.Subagents.Single().Name).IsEqualTo("Explore");
            await Assert.That(vm.Chat.Tasks.Rows.Single()).IsSameReferenceAs(vm.WorkContext.Subagents.Single());
            await vm.TeardownAsync();
        });
    }

    /// A running foreground subagent is named by its meta file, and its own transcript, every line of it a
    /// sidechain record, opens in place of the chat.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_running_local_subagent_opens_its_own_transcript_in_place_of_the_chat() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var time = new FakeTimeProvider();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), time);
            var path = Tmp.CreateFile("t.jsonl", [AgentCallLine]);
            Tmp.CreateFile(["t", "subagents", "agent-s1.meta.json"], """{"toolUseId":"toolu_A","requestShape":"foreground"}""");
            Tmp.CreateFile(["t", "subagents", "agent-s1.jsonl"],
                """{"type":"assistant","isSidechain":true,"message":{"content":[{"type":"text","text":"Found the chat surfaces"}]}}""" + "\n");

            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with { TranscriptPath = path });
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (vm.Chat!.PendingReadForTesting ?? Task.CompletedTask);
            var row = vm.WorkContext.Subagents.Single();
            await Assert.That(row.AgentId).IsEqualTo("s1");

            vm.WorkContext.OpenRunCommand.Execute(row).Subscribe();
            var pane = vm.Subagent!;
            time.Advance(ChatTabViewModel.PollInterval);
            await (pane.Chat.PendingReadForTesting ?? Task.CompletedTask);

            await Assert.That(vm.ShowsSubagent).IsTrue();
            await Assert.That(vm.ShowsChat).IsFalse();
            await Assert.That(pane.Chat.Items.OfType<AssistantTextItem>().Single().Text).IsEqualTo("Found the chat surfaces");
            await Assert.That(vm.Chat.Items.OfType<AssistantTextItem>()).IsEmpty();
            await vm.TeardownAsync();
        });
    }

    const string AgentLaunchLine = """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_A","content":[{"type":"text","text":"Async agent launched successfully."}]}]},"toolUseResult":{"isAsync":true,"status":"async_launched","agentId":"s1"}}""";

    /// The background-tasks band opens a subagent's transcript the way the sidebar does.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_background_subagent_opens_its_own_transcript_from_the_composer_band() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            var time = new FakeTimeProvider();
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), time);
            var path = Tmp.CreateFile("t.jsonl", [AgentCallLine, AgentLaunchLine]);
            Tmp.CreateFile(["t", "subagents", "agent-s1.jsonl"],
                """{"type":"assistant","isSidechain":true,"message":{"content":[{"type":"text","text":"Found the chat surfaces"}]}}""" + "\n");

            daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with { TranscriptPath = path });
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (vm.Chat!.PendingReadForTesting ?? Task.CompletedTask);
            var row = vm.Chat.Tasks.Rows.Single();
            await Assert.That(row.CanOpen).IsTrue();

            vm.Chat.Tasks.OpenRunCommand.Execute(row).Subscribe();
            var pane = vm.Subagent!;
            time.Advance(ChatTabViewModel.PollInterval);
            await (pane.Chat.PendingReadForTesting ?? Task.CompletedTask);

            await Assert.That(vm.ShowsSubagent).IsTrue();
            await Assert.That(pane.Chat.Items.OfType<AssistantTextItem>().Single().Text).IsEqualTo("Found the chat surfaces");
            await vm.TeardownAsync();
        });
    }

    const string ShellCallLine = """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"toolu_S","name":"Bash","input":{"command":"make check"}}]}}""";
    const string ShellLaunchLine = """{"type":"user","message":{"role":"user","content":[{"tool_use_id":"toolu_S","type":"tool_result","content":"Command running in background with ID: b1.","is_error":false}]},"toolUseResult":{"stdout":"","stderr":"","interrupted":false,"isImage":false,"noOutputExpected":false,"backgroundTaskId":"b1"}}""";

    /// The rail reads a session's running commands from here; the subagent beside it is left
    /// out, since the daemon already counts that one. A closed workspace hands its feed and runs on, so the
    /// count carries on without the transcript being read again. A finished turn with a command still
    /// running is Idle in the header and on the rail, and both name the command.
    [Test]
    [Arguments("command")]
    [Arguments("session")]
    [Arguments("removed")]
    [NotInParallel("AvaloniaSession")]
    public async Task Running_background_commands_stay_counted_after_navigation_and_clear_when_finished(string finish) {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            using var directory = new FakeAgentDirectory();
            var time = new FakeTimeProvider();
            var lane = new FakeServerLane();
            using var access = new SessionAccessService(lane, time);
            SessionRunMonitor? monitor = null;
            using var commands = new SessionRunActivity((key, report, ended, handoff) =>
                monitor = new SessionRunMonitor(key, report, ended, daemon, directory, access,
                    FakeSessionEvents.Paged(_ => Task.FromResult(new SessionDetailFetch(null))), lane, time, handoff));
            IReadOnlyDictionary<string, RunningWork> latest = new Dictionary<string, RunningWork>();
            using var subscription = commands.Running.Subscribe(running => latest = running);
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), time, commands: commands);
            var path = Tmp.CreateFile("t.jsonl", [AgentCallLine, ShellCallLine, ShellLaunchLine]);
            var dto = Agent("a1", "claude", hasTerminal: true) with { TranscriptPath = path, AwaitingInput = true };
            using var selected = new BehaviorSubject<string?>("a1");
            using var railRow = new RailSessionViewModel(AgentRow.FromLocal(dto, new RepoIdentity("repo", "repo")),
                selected, Observable.Return<IReadOnlySet<string>>(new HashSet<string>()), Observable.Return(false),
                _ => { }, _ => { }, time, agentsRunningWork: commands.Running);
            daemon.Agents.AddOrUpdate(dto);
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (vm.Chat!.PendingReadForTesting ?? Task.CompletedTask);

            await Assert.That(latest.GetValueOrDefault("local:a1").Commands).IsEqualTo(1);
            await Assert.That(vm.Chat.AgentStatus.Kind).IsEqualTo(AgentStatusKind.Idle);
            await Assert.That(vm.Chat.AgentStatus.Tip).Contains("1 command running");
            selected.OnNext("another-agent");
            // Blanked in place, same length: a monitor that carries on from the chat's feed reads none of it,
            // and one that read the transcript again from the start would find no command running.
            File.WriteAllText(path, new string(' ', (int)new FileInfo(path).Length - 1) + "\n");
            await vm.TeardownAsync();
            await (monitor!.PendingReadForTesting ?? Task.CompletedTask);
            await Assert.That(latest.GetValueOrDefault("local:a1").Commands).IsEqualTo(1);
            await Assert.That(railRow.Status.Kind).IsEqualTo(AgentStatusKind.Idle);
            await Assert.That(railRow.RunningCommandsTip).IsEqualTo("1 command running");

            if (finish == "session") daemon.Agents.AddOrUpdate(daemon.Agents.Lookup("a1").Value with { Status = "Completed" });
            else if (finish == "removed") daemon.Agents.RemoveKey("a1");
            else File.AppendAllText(path, Notification("b1", "toolu_S", "done") + Notification("s1", "toolu_A", "done"));
            time.Advance(ChatTabViewModel.PollInterval);
            await WaitUntilAsync(() => !latest.ContainsKey("local:a1"), what: "background command completion");
            await Assert.That(latest.ContainsKey("local:a1")).IsFalse();
            await Assert.That(railRow.HasRunningCommands).IsFalse();
        });
    }

    static string Notification(string taskId, string? callId, string summary) {
        var call = callId is null ? "" : $"""<tool-use-id>{callId}</tool-use-id>\n""";
        return $$$"""{"type":"user","origin":{"kind":"task-notification"},"message":{"role":"user","content":"<task-notification>\n<task-id>{{{taskId}}}</task-id>\n{{{call}}}<status>completed</status>\n<summary>{{{summary}}}</summary>\n</task-notification>"}}""" + "\n";
    }

    sealed record TrackedRail(WorkspaceViewModel Vm, RailSessionViewModel Row, FakeTimeProvider Time, string Path,
        Func<IReadOnlyDictionary<string, RunningWork>> Latest, Func<SessionRunMonitor> Monitor);

    /// A session at rest whose daemon count is zero, as it reads while its subagents are paused,
    /// with a workspace reporting into a rail row.
    async Task OnTrackedRail(string[] transcript, Func<TrackedRail, Task> body) {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            using var directory = new FakeAgentDirectory();
            var time = new FakeTimeProvider();
            var lane = new FakeServerLane();
            using var access = new SessionAccessService(lane, time);
            SessionRunMonitor? monitor = null;
            using var runs = new SessionRunActivity((key, report, ended, handoff) =>
                monitor = new SessionRunMonitor(key, report, ended, daemon, directory, access,
                    FakeSessionEvents.Paged(_ => Task.FromResult(new SessionDetailFetch(null))), lane, time, handoff));
            IReadOnlyDictionary<string, RunningWork> latest = new Dictionary<string, RunningWork>();
            using var subscription = runs.Running.Subscribe(running => latest = running);
            var vm = Build(daemon, NewActions(new ScriptedLocalControlOps(), new RecordingNotifier(), new RecordingOpener()), new FakeTerminalAttachClientFactory(), time, commands: runs);
            var path = Tmp.CreateFile("t.jsonl", transcript);
            var dto = Agent("a1", "claude", hasTerminal: true) with { TranscriptPath = path, AwaitingInput = true, LiveSubagents = 0 };
            using var railRow = new RailSessionViewModel(AgentRow.FromLocal(dto, new RepoIdentity("repo", "repo")),
                new BehaviorSubject<string?>("a1"), Observable.Return<IReadOnlySet<string>>(new HashSet<string>()), Observable.Return(false),
                _ => { }, _ => { }, time, agentsRunningWork: runs.Running);
            daemon.Agents.AddOrUpdate(dto);
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (vm.Chat!.PendingReadForTesting ?? Task.CompletedTask);
            await body(new(vm, railRow, time, path, () => latest, () => monitor!));
        });
    }

    /// The composer's rows, the chat's status and the rail agree, and go on agreeing once the
    /// workspace closes, until the subagent ends.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_paused_subagent_stays_counted_in_the_chat_and_the_rail_after_navigation() {
        string[] transcript = [AgentCallLine, AgentLaunchLine,
            Notification("s1", "toolu_A", "Agent is waiting on its own background work").TrimEnd()];
        await OnTrackedRail(transcript, async rail => {
            await Assert.That(rail.Latest().GetValueOrDefault("local:a1")).IsEqualTo(new RunningWork(0, 1));
            await Assert.That(rail.Vm.Chat!.AgentStatus.Kind).IsEqualTo(AgentStatusKind.Idle);
            await Assert.That(rail.Vm.Chat.AgentStatus.Tip).Contains("1 subagent running");
            await Assert.That(rail.Row.Status.Kind).IsEqualTo(AgentStatusKind.Idle);
            await Assert.That(rail.Row.RunningSubagentsTip).IsEqualTo("1 subagent running");

            await rail.Vm.TeardownAsync();
            await (rail.Monitor().PendingReadForTesting ?? Task.CompletedTask);
            await Assert.That(rail.Row.RunningSubagentsTip).IsEqualTo("1 subagent running");

            File.AppendAllText(rail.Path, Notification("s1", "toolu_A", "done"));
            rail.Time.Advance(ChatTabViewModel.PollInterval);
            await WaitUntilAsync(() => !rail.Latest().ContainsKey("local:a1"), what: "subagent completion");
            await Assert.That(rail.Row.HasRunningSubagents).IsFalse();
        });
    }

    /// Only the meta file names a foreground subagent, so a monitor that dropped the feed's own
    /// signals would never match a report carrying the agent id alone, and the row would run on.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_closed_workspace_ends_a_subagent_only_its_meta_file_named() {
        await OnTrackedRail([AgentCallLine], async rail => {
            await rail.Vm.TeardownAsync();
            await (rail.Monitor().PendingReadForTesting ?? Task.CompletedTask);
            await Assert.That(rail.Latest().GetValueOrDefault("local:a1")).IsEqualTo(new RunningWork(0, 1));

            Tmp.CreateFile(["t", "subagents", "agent-s1.meta.json"], """{"toolUseId":"toolu_A"}""");
            var before = rail.Monitor().PendingReadForTesting;
            rail.Time.Advance(ChatTabViewModel.PollInterval);
            await WaitUntilAsync(() => rail.Monitor().PendingReadForTesting is { IsCompleted: true } read && read != before, what: "the meta file's read");

            File.AppendAllText(rail.Path, Notification("s1", null, "done"));
            rail.Time.Advance(ChatTabViewModel.PollInterval);
            await WaitUntilAsync(() => !rail.Latest().ContainsKey("local:a1"), what: "subagent completion");
        });
    }

    /// One eligible local session; each case below breaks exactly one condition.
    sealed class RenameHarness {
        public readonly FakeDaemonClientService Daemon = new();
        public readonly ScriptedLocalControlOps Ops = new();
        public readonly BehaviorSubject<bool> OnAppServer = new(true);
        public readonly BehaviorSubject<string?> AppSubject = new("u1");
        public readonly RecordingNotifier Notifier = new();
        public string[] Capabilities = [RenameWire.Capability];
        public string? DaemonSubject = "u1";
        public bool? IsPrivate = false;
        public string? SessionId = "s1";
        public string? Status;

        public WorkspaceViewModel Build() {
            Daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, Capabilities));
            var snap = FakeDaemonClientService.Snap();
            Daemon.SnapshotsSubject.OnNext(snap with { Daemon = snap.Daemon with { UserSubject = DaemonSubject } });
            var vm = new WorkspaceViewModel("a1", Daemon, WorkspaceFixtures.NewActions(), new FakeTerminalAttachClientFactory().Factory,
                () => new FakeTerminalSurface(), new FakeTimeProvider(), new RecordingOpener(), new FakePermissionService(),
                new FakeWorkContextSource(), Ops, new NoAttachmentUploader(),
                localDaemonOnAppServer: OnAppServer, appSubject: AppSubject, notifier: Notifier);
            var dto = Agent("a1", "claude", hasTerminal: false, repoPath: "/repo/myproj",
                sessionId: SessionId, isPrivate: IsPrivate) with { Title = "Old name" };
            Daemon.Agents.AddOrUpdate(Status is { } status ? dto with { Status = status } : dto);
            return vm;
        }
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_eligible_local_session_offers_rename_and_renames_through_the_daemon() {
        await RunOnUiAsync(async () => {
            var h = new RenameHarness();
            h.Ops.Rename = _ => Task.FromResult(new SessionRenameAckDto(true, null, "New name"));
            var vm = h.Build();
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);

            await Assert.That(vm.TitleEditor.Title).IsEqualTo("Old name");
            await Assert.That(vm.TitleEditor.CanBeginRename).IsTrue();

            await vm.TitleEditor.BeginEditCommand.Execute();
            vm.TitleEditor.Draft = "New name";
            await vm.TitleEditor.SaveCommand.Execute();

            await Assert.That(h.Ops.RenamePayloads).IsEquivalentTo(new[] { new SessionRenameDto("a1", "New name", "u1") });
            await Assert.That(vm.TitleEditor.IsEditing).IsFalse();
            await Assert.That(vm.TitleEditor.Title).IsEqualTo("New name");
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_refused_local_rename_reports_the_daemon_reason() {
        await RunOnUiAsync(async () => {
            var h = new RenameHarness();
            h.Ops.Rename = _ => Task.FromResult(new SessionRenameAckDto(false, SessionRenameReasons.NotOwned, null));
            var vm = h.Build();
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);

            await vm.TitleEditor.BeginEditCommand.Execute();
            vm.TitleEditor.Draft = "New name";
            await vm.TitleEditor.SaveCommand.Execute();

            await Assert.That(h.Notifier.Notified).IsEquivalentTo(new[] { "You can't rename a session you don't own" });
            await Assert.That(vm.TitleEditor.IsEditing).IsTrue();
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments("older daemon")]
    [Arguments("different user")]
    [Arguments("daemon signed out")]
    [Arguments("app signed out")]
    [Arguments("other server")]
    [Arguments("private agent")]
    [Arguments("privacy unknown")]
    [Arguments("no session id")]
    [Arguments("completed agent")]
    [Arguments("failed agent")]
    public async Task Rename_is_not_offered_for_an_ineligible_local_session(string breaks) {
        await RunOnUiAsync(async () => {
            var h = new RenameHarness();
            switch (breaks) {
                case "older daemon": h.Capabilities = []; break;
                case "different user": h.DaemonSubject = "u2"; break;
                case "daemon signed out": h.DaemonSubject = null; break;
                case "app signed out": h.AppSubject.OnNext(null); break;
                case "other server": h.OnAppServer.OnNext(false); break;
                case "private agent": h.IsPrivate = true; break;
                case "privacy unknown": h.IsPrivate = null; break;
                case "no session id": h.SessionId = null; break;
                case "completed agent": h.Status = "Completed"; break;
                case "failed agent": h.Status = "Failed"; break;
            }
            var vm = h.Build();
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);

            await Assert.That(vm.TitleEditor.CanBeginRename).IsFalse();
            await Assert.That(((System.Windows.Input.ICommand)vm.TitleEditor.BeginEditCommand).CanExecute(null)).IsFalse();
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_daemon_switching_accounts_mid_edit_cancels_it() {
        await RunOnUiAsync(async () => {
            var h = new RenameHarness();
            var vm = h.Build();
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await vm.TitleEditor.BeginEditCommand.Execute();

            var snap = FakeDaemonClientService.Snap();
            h.Daemon.SnapshotsSubject.OnNext(snap with { Daemon = snap.Daemon with { UserSubject = "u2" } });

            await Assert.That(vm.TitleEditor.IsEditing).IsFalse();
            await Assert.That(vm.TitleEditor.CanBeginRename).IsFalse();
            await vm.TeardownAsync();
        });
    }
}
