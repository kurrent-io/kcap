using System.Text.Json;
using System.Collections.Specialized;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Reactive.Subjects;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.Composer;
using Capacitor.App.Views;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.LocalIpc;
using DynamicData;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Enums;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.Views;

/// Headless rendering acceptance for the Chat tab on its own: the view is hosted directly with a
/// ChatTabViewModel DataContext, so what is under test is exactly ChatTabView's list virtualization
/// and follow-tail, not WorkspaceView's tab swap. Same session rules as every UI suite here —
/// RunOnUiAsync plus [NotInParallel("AvaloniaSession")].
public partial class ChatTabViewSmokeTests {
    [TempDir] public required TempDir Tmp { get; init; }

    const string UserLine = """{"type":"user","message":{"role":"user","content":"hello"}}""";
    const string AssistantLinkLine = """{"type":"assistant","message":{"content":[{"type":"text","text":"See [docs](https://example.com/docs) now."}]}}""";
    const string ToolCallLine = """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"Bash","input":{"command":"ls -la"}}]}}""";
    const string ThinkingLine = """{"type":"assistant","message":{"content":[{"type":"thinking","thinking":"weighing it"}]}}""";
    const string ToolResultLine = """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t1","content":"ok"}]}}""";
    const string PublishCallLine = """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"toolu_pub","name":"mcp__plugin_kcap_kcap-artefacts__publish_artefact","input":{"title":"Retention brief","html":"<p>x</p>"}}]}}""";
    const string PublishResultLine = """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"toolu_pub","content":"{\"artefact\":{\"artefact_id\":\"01ec\",\"title\":\"Retention brief\",\"owner_user_id\":\"u1\",\"visibility\":\"org\",\"latest_version\":1,\"updated_at\":\"2026-10-07T10:00:00Z\",\"is_owner\":true,\"url\":\"https://kurrent.kcap.ai/artefacts/01ec\"}}"}]}}""";
    const string ToolErrorLine = """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t1","content":"boom","is_error":true}]}}""";
    static readonly TimeSpan CrDelay = TimeSpan.FromMilliseconds(150);
    const string ReadCallLine = """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t2","name":"Read","input":{"file_path":"/repo/x/src/a.cs"}}]}}""";
    const string ReadResultLine = """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t2","content":"ok"}]}}""";
    const string AgentCallLine = """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"toolu_A","name":"Agent","input":{"description":"Map desktop chat UI surfaces","prompt":"go","subagent_type":"Explore"}}]}}""";
    const string AgentLaunchLine = """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_A","content":[{"type":"text","text":"Async agent launched successfully."}]}]},"toolUseResult":{"isAsync":true,"status":"async_launched","agentId":"a9f262478e032f427","description":"Map desktop chat UI surfaces","prompt":"go"}}""";
    const string AgentFinishLine = """{"type":"user","origin":{"kind":"task-notification"},"message":{"role":"user","content":"<task-notification>\n<task-id>a9f262478e032f427</task-id>\n<tool-use-id>toolu_A</tool-use-id>\n<output-file>/tmp/x.output</output-file>\n<status>completed</status>\n<summary>Agent \"Map desktop chat UI surfaces\" finished</summary>\n</task-notification>"}}""";

    // A full-width column still leaves a handle strip either side of it.
    const double HandleStrips = 40;

    static string CallLine(int n) => ToolCallLine.Replace("\"t1\"", $"\"t{n}\"");
    static string ResultLine(int n) => ToolResultLine.Replace("\"t1\"", $"\"t{n}\"");

    // The short tail leaves its preceding tall reply unmeasured until the reader scrolls up.
    static string[] UnevenHistory(int sentences = 1) {
        var paragraph = string.Join(" ", Enumerable.Repeat("A longer reply whose paragraphs wrap across the chat column.", sentences));
        var prose = string.Join("\\n\\n", Enumerable.Repeat(paragraph, 20));
        var tall = "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"" + prose + "\"}]}}";
        return Enumerable.Range(0, 60).SelectMany(_ => new[] { tall, UserLine, UserLine, UserLine, UserLine, UserLine })
            .Concat([UserLine, UserLine]).ToArray();
    }

    static List<Control> ToolRows(ChatTabView view) => view.GetVisualDescendants().OfType<Control>()
        .Where(c => c is { Name: "ToolCallRow", DataContext: ToolCallItem }).ToList();
    static Button Summary(ChatTabView view) => view.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("toolSummary") && b.DataContext is ToolGroupItem);
    static Button? SummaryOrNull(ChatTabView view) => view.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("toolSummary") && b.DataContext is ToolGroupItem);
    static ToolGroupItem OnlyGroup(Host host) => host.Chat.Items.OfType<ToolGroupItem>().Single();

    /// A synthetic pointer event hit-tests the compositor's last committed scene, which layout alone
    /// does not refresh: a control shown since the last frame is invisible to the click until the
    /// render timer ticks. One tick is enough on macOS/Linux; Windows headless sometimes needs a
    /// second before a freshly-shown summary button is in the scene (tool groups nest under a Border).
    /// Aim at the control's center — a (2,2) corner miss is easy when DPI scales.
    static Point PresentAndLocate(Host host, Control target) {
        host.Settle();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        host.Window.UpdateLayout();
        if (target.Bounds.Width < 1 || target.Bounds.Height < 1)
            throw new InvalidOperationException(
                $"Click target '{target.GetType().Name}' has empty bounds after present; cannot hit-test.");
        var local = new Point(target.Bounds.Width / 2, target.Bounds.Height / 2);
        return target.TranslatePoint(local, host.Window)
            ?? throw new InvalidOperationException("Click target is not under the window.");
    }

    static void Click(Host host, Control target) {
        var origin = PresentAndLocate(host, target);
        host.Window.MouseDown(origin, MouseButton.Left);
        host.Window.MouseUp(origin, MouseButton.Left);
        host.Settle();
    }

    /// A wheel gesture over the list, big enough to reach the top. The reader's own scrolling has to
    /// arrive as input: follow-tail tells the reader apart from layout by the gesture, so a bare
    /// Offset assignment reads as the panel's doing and is followed.
    static void WheelUp(Host host) {
        var list = host.View.FindControl<ItemsControl>("ChatItems")!;
        var center = list.TranslatePoint(new Point(list.Bounds.Width / 2, list.Bounds.Height / 2), host.Window)!.Value;
        host.Window.MouseWheel(center, new Vector(0, 100_000));
    }

    sealed class Host {
        bool _shown;
        readonly ReplaySubject<AgentPresence> _presence = new(1);

        public FakeDaemonClientService Daemon { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public FakeTerminalAttachClientFactory Attach { get; } = new();
        public RecordingOpener Opener { get; } = new();
        public FakePermissionService Permissions { get; } = new();
        SessionRuns Runs { get; }
        public TerminalTabViewModel Terminal { get; }
        public ChatTabViewModel Chat { get; }
        public ChatTabView View { get; }
        public Window Window { get; }
        public ScrollViewer Scroll => View.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "ChatScroll");
        public bool HasScroll => View.GetVisualDescendants().OfType<ScrollViewer>().Any(s => s.Name == "ChatScroll");
        public TextBox Composer => View.FindControl<TextBox>("ComposerInput")!;

        /// `show: false` leaves the window unshown, so the view has no template and no
        /// ScrollViewer until Show() is called — the order production takes, where the tab's
        /// first read starts before the workspace view exists.
        public Host(bool show = true, IObservable<string?>? sessionId = null, IObservable<Cli.Core.Accounts.AccountsSnapshotDto?>? accountReadings = null,
                ChatFindMemory? findMemory = null, IObservable<HandoffOutcomeViewModel?>? handoffOutcome = null, PendingWakeUps? wakeUps = null,
                bool marks = true, ComposerPicker? picker = null,
                ChatReadingPositions? readingPositions = null, ChatMarks? chatMarks = null) {
            Runs = new SessionRuns(Time);
            Terminal = new TerminalTabViewModel("a1", Daemon, Attach.Factory, () => new FakeTerminalSurface(), Time);
            Chat = new ChatTabViewModel(
                "a1", Daemon, new TerminalChatInput(Terminal, "a1", Daemon, new ScriptedLocalControlOps(), _presence), new NoAttachmentUploader(), TranscriptChat.For("claude"), Opener, Time, Permissions, Runs,
                sessionId: sessionId, localDaemonOnAppServer: Observable.Return(true),
                accountReadings: accountReadings, usageClock: Observable.Return(StripReadings.Now), findMemory: findMemory,
                handoffOutcome: handoffOutcome, wakeUps: wakeUps, chatMarks: marks ? chatMarks ?? new ChatMarks() : null,
                readingPositions: readingPositions) { Picker = picker };
            View = new ChatTabView { DataContext = Chat };
            Window = new Window { Content = View, Width = 800, Height = 600 };
            if (!show) return;
            Show();
        }

        public void Show() {
            Window.Show();
            _shown = true;
            Settle();
        }

        public void Settle() {
            Dispatcher.UIThread.RunJobs();
            if (_shown) Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }

        /// The rest of what the composer needs before it takes attachments: a daemon advertising
        /// the capability, over a session working in its own worktree.
        public void AllowAttachments() {
            Daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["input/2"]));
            _presence.OnNext(new AgentPresence(Agent("a1", "claude", hasTerminal: true, workLocation: WorkLocationText.Owned), false));
            Settle();
        }

        /// A loaded transcript over a read-write attached terminal — the one state in which the
        /// composer's send is accepted.
        public async Task<FakeTerminalAttachClient> AttachAsync(string path) {
            await LoadAsync(path);
            var client = Attach.Created[^1];
            await client.TriggerAttached([]);
            Dispatcher.UIThread.RunJobs();
            return client;
        }

        /// Real key events into the focused composer: the TextBox's own key handling is exactly
        /// what these tests are about, so the text cannot be poked into the view model instead.
        public void Type(string text) {
            Composer.Focus();
            Dispatcher.UIThread.RunJobs();
            Window.KeyTextInput(text);
            Dispatcher.UIThread.RunJobs();
        }

        public void PressEnter(RawInputModifiers modifiers) {
            Window.KeyPressQwerty(PhysicalKey.Enter, modifiers);
            Dispatcher.UIThread.RunJobs();
        }

        public void Press(PhysicalKey key) {
            Window.KeyPressQwerty(key, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
        }

        /// Types, sends with Enter and lets the CR go out, so the next send is accepted.
        public async Task SendAsync(params string[] lines) {
            for (var i = 0; i < lines.Length; i++) {
                if (i > 0) PressEnter(RawInputModifiers.Shift);
                Type(lines[i]);
            }
            PressEnter(RawInputModifiers.None);
            Time.Advance(CrDelay);
            await Terminal.PendingDeliveryForTesting!;
        }

        public async Task LoadAsync(string path) {
            Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with { TranscriptPath = path });
            await (Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (Chat.PendingReadForTesting ?? Task.CompletedTask);
            Settle();
        }

        public async Task AppendAndTickAsync(string path, int lines) {
            File.AppendAllLines(path, Enumerable.Repeat(UserLine, lines));
            Time.Advance(ChatTabViewModel.PollInterval);
            await (Chat.PendingReadForTesting ?? Task.CompletedTask);
        }

        public async Task AppendLinesAndTickAsync(string path, params string[] lines) {
            File.AppendAllLines(path, lines);
            Time.Advance(ChatTabViewModel.PollInterval);
            await (Chat.PendingReadForTesting ?? Task.CompletedTask);
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }

        public bool AtBottom() => Scroll.Offset.Y + Scroll.Viewport.Height >= Scroll.Extent.Height - 1;

        public async Task CloseAsync() {
            Window.Close();
            Dispatcher.UIThread.RunJobs();
            await Chat.TeardownAsync();
            await Terminal.TeardownAsync();
        }
    }

    /// A remote session opens on its last message with space held for the events before it. A reader who
    /// scrolls up to the first loaded row pages the older events into that space: the row they were
    /// reading stays put and the scroll range barely moves, down to event zero.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Scrolling_up_pages_older_rows_into_held_space_without_moving_the_reading_row() => RunOnUiAsync(async () => {
        var time = new FakeTimeProvider();
        var lane = new FakeServerLane();
        using var access = new BehaviorSubject<SessionAccessState>(SessionAccessState.Established);
        var server = new FakeSessionEvents([.. Enumerable.Range(0, 700).Select(i =>
            RemoteFixtures.Event(i, CanonicalEventTypes.AssistantTextGenerated, $$"""{"content":"message {{i}}"}"""))]);
        RemoteTranscriptFeed? feed = null;
        var chat = new ChatTabViewModel("a1", AgentOrigin.Remote,
            Observable.Return(new ChatSessionInfo("Ended", "Ended", "gemini", null, null, null, true, "", "s1")), Observable.Return<string[]?>(null),
            new ViewModels.AcceptingChatPromptInput(), new NoAttachmentUploader(), key => feed = new RemoteTranscriptFeed(key, "gemini", access, server.Reader, lane, time, _ => { }) { ReadsAheadWithin = 0 },
            new RecordingOpener(), time, new FakePermissionService(), new SessionRuns(time));
        var view = new ChatTabView { DataContext = chat };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        void Settle() {
            for (var frame = 0; frame < 30; frame++) {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
        }
        var list = view.FindControl<ItemsControl>("ChatItems")!;
        ScrollViewer Scroll() => view.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "ChatScroll");
        string? TextOf(object? item) => (item as AssistantTextItem)?.Text;
        ChatVirtualizingPanel Panel() => (ChatVirtualizingPanel)list.ItemsPanelRoot!;
        async Task PageAsync(int expected) {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.Gate = () => release.Task;
            // The reader's own scroll stops following the tail; then the top half of the view is on the held
            // space and the bottom half on the first loaded rows.
            var center = list.TranslatePoint(new Point(list.Bounds.Width / 2, list.Bounds.Height / 2), window)!.Value;
            window.MouseWheel(center, new Vector(0, 1));
            Settle();
            var firstRow = Panel().TranslatePoint(new Point(0, Panel().Reserve), Scroll())!.Value.Y + Scroll().Offset.Y;
            Scroll().Offset = new Vector(0, firstRow - Scroll().Viewport.Height / 2);
            Settle();
            await Assert.That(feed!.IsLoadingOlder).IsTrue();
            var item = chat.Items[0];
            var top = list.ContainerFromItem(item)!.TranslatePoint(default, Scroll())!.Value.Y;
            var extent = Scroll().Extent.Height;
            release.SetResult();
            await feed.PendingOlderForTesting!;
            await WaitUntilAsync(() => chat.Items.Count == expected, what: $"{expected} rows");
            Settle();
            var after = list.ContainerFromItem(item)?.TranslatePoint(default, Scroll())?.Y;
            await Assert.That(after).IsNotNull();
            await Assert.That(Math.Abs(after!.Value - top)).IsLessThan(2);
            // Only the estimate's error moves the range: the page fills space that was already there.
            await Assert.That(Math.Abs(Scroll().Extent.Height - extent)).IsLessThan(extent * 0.02);
        }
        window.Show();
        try {
            await WaitUntilAsync(() => chat.Items.Count == 300, what: "the seed");
            Settle();
            await Assert.That(TextOf(chat.Items[^1])).IsEqualTo("message 699");
            await Assert.That(Scroll().Offset.Y + Scroll().Viewport.Height).IsGreaterThanOrEqualTo(Scroll().Extent.Height - 2);
            await Assert.That(Panel().Reserve).IsGreaterThan(Scroll().Viewport.Height);

            await PageAsync(600);
            // A reader wholly inside the held space keeps their offset when the reading layout remeasures every row.
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.Gate = () => release.Task;
            Scroll().Offset = new Vector(0, Panel().Reserve / 4);
            Settle();
            var held = Scroll().Offset.Y;
            Panel().ReadingLayout++;
            Settle();
            await Assert.That(Scroll().Offset.Y).IsEqualTo(held).Within(1);
            // One straddling the held space's end keeps the first row where it was on the screen.
            Scroll().Offset = new Vector(0, Panel().Reserve - Scroll().Viewport.Height / 2);
            Settle();
            var above = Panel().Reserve - Scroll().Offset.Y;
            Panel().ReadingLayout++;
            Settle();
            await Assert.That(Panel().Reserve - Scroll().Offset.Y).IsEqualTo(above).Within(1);
            release.SetResult();
            await feed!.PendingOlderForTesting!;
            await WaitUntilAsync(() => chat.Items.Count == 700, what: "the last page");
            Settle();
            await Assert.That(TextOf(chat.Items[0])).IsEqualTo("message 0");
            await Assert.That(feed!.HasOlder).IsFalse();
            await Assert.That(Panel().Reserve).IsEqualTo(0);

            // A scroll asked for right after rows go in above lands where it was asked to, not where the
            // insertion's pending correction would put it.
            var rows = (Avalonia.Collections.AvaloniaList<ChatItemViewModel>)chat.Items;
            rows.InsertRange(0, [new AssistantTextItem("extra 1"), new AssistantTextItem("extra 2")]);
            list.ScrollIntoView(500);
            Settle();
            var target = list.ContainerFromIndex(500)?.TranslatePoint(default, Scroll())?.Y;
            await Assert.That(target).IsNotNull();
            await Assert.That(target!.Value).IsBetween(-1, Scroll().Viewport.Height);

            // A jump straight back to where the reader was before the insert realizes the rows there.
            Scroll().Offset = new Vector(0, 0);
            Settle();
            await Assert.That(list.ContainerFromIndex(0)).IsNotNull();

            // A scroll to a row past the extent laid out before the insert still reaches it once layout grows.
            rows.InsertRange(0, [.. Enumerable.Range(0, 300).Select(i => new AssistantTextItem($"page {i}"))]);
            list.ScrollIntoView(rows.Count - 1);
            Settle();
            var last = list.ContainerFromIndex(rows.Count - 1)?.TranslatePoint(default, Scroll())?.Y;
            await Assert.That(last).IsNotNull();
            await Assert.That(last!.Value).IsBetween(-1, Scroll().Viewport.Height);

            // A scroll the reader makes before an insertion's correction lands is kept, measured from the reading row.
            var middle = list.TranslatePoint(new Point(list.Bounds.Width / 2, list.Bounds.Height / 2), window)!.Value;
            window.MouseWheel(middle, new Vector(0, 100_000));
            Settle();
            list.ScrollIntoView(rows.Count / 2);
            Settle();
            var reading = list.GetRealizedContainers()
                .Select(container => (container, top: container.TranslatePoint(default, Scroll())!.Value.Y))
                .Where(row => row.top + row.container.Bounds.Height > 1)
                .MinBy(row => row.top);
            rows.InsertRange(0, [new AssistantTextItem("extra 3"), new AssistantTextItem("extra 4")]);
            Scroll().Offset = new Vector(0, Scroll().Offset.Y - 60);
            Settle();
            var moved = list.ContainerFromItem(reading.container.DataContext!)?.TranslatePoint(default, Scroll())?.Y;
            await Assert.That(moved).IsNotNull();
            await Assert.That(Math.Abs(moved!.Value - (reading.top + 60))).IsLessThan(2);
        } finally {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await chat.TeardownAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Find_scrolls_to_and_marks_each_match_and_escape_clears_the_marks() => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            var lines = new[] { Reply("The needle is up here.") }
                .Concat(Enumerable.Repeat(UserLine, 80))
                .Concat([Reply("And a needle down here.")]).ToArray();
            await host.LoadAsync(Tmp.CreateFile("find.jsonl", lines));
            var input = host.View.FindControl<TextBox>("FindInput")!;
            var summary = host.View.FindControl<TextBlock>("FindSummary")!;

            host.View.OpenFind();
            host.Settle();
            await Assert.That(input.IsFocused).IsTrue();
            host.Window.KeyTextInput("needle");
            host.Settle();

            // The reader is at the tail, so the first match is the one in view there.
            await Assert.That(summary.Text).IsEqualTo("2 of 2");
            await Assert.That(CurrentMark(host)?.DataContext).IsSameReferenceAs(host.Chat.Items[^1]);

            host.PressEnter(RawInputModifiers.None);
            host.Settle();
            await Assert.That(summary.Text).IsEqualTo("1 of 2");
            var top = CurrentMark(host);
            await Assert.That(top?.DataContext).IsSameReferenceAs(host.Chat.Items[0]);
            var at = top!.TranslatePoint(top.FindMatchBounds(0)!.Value.Center, host.Scroll)!.Value;
            await Assert.That(at.Y).IsBetween(0, host.Scroll.Viewport.Height);
            await Assert.That(host.AtBottom()).IsFalse();

            host.Press(PhysicalKey.Escape);
            await Assert.That(host.View.FindControl<Border>("FindBar")!.IsVisible).IsFalse();
            await Assert.That(host.View.GetVisualDescendants().OfType<MarkdownView>().Sum(v => v.FindMatchCount)).IsEqualTo(0);
        } finally {
            await host.CloseAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Find_and_connection_recovery_actions_remain_usable_together() => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            var lines = new[] { Reply("The needle is up here.") }
                .Concat(Enumerable.Repeat(UserLine, 80))
                .Concat([Reply("And a needle down here.")]).ToArray();
            await host.LoadAsync(Tmp.CreateFile("find-reconnecting.jsonl", lines));
            host.View.OpenFind();
            host.Chat.WorkspaceNotice = SessionConnectionPresentation.Reconnecting();
            host.Settle();

            var find = host.View.FindControl<Border>("FindBar")!;
            var input = host.View.FindControl<TextBox>("FindInput")!;
            var banner = host.View.FindControl<SessionConnectionNotice>("ChatConnectionBanner")!;
            await Assert.That(find.IsEffectivelyVisible).IsTrue();
            await Assert.That(banner.IsEffectivelyVisible).IsTrue();
            await Assert.That(input.IsFocused).IsTrue();
            host.Window.KeyTextInput("needle");
            host.Settle();
            await Assert.That(host.Chat.Find.MatchCount).IsEqualTo(2);
            var first = host.Chat.Find.CurrentIndex;

            Click(host, host.View.FindControl<Button>("FindNext")!);
            await Assert.That(host.Chat.Find.CurrentIndex).IsEqualTo((first + 1) % 2);
            await Assert.That(CurrentMark(host)?.DataContext)
                .IsSameReferenceAs(host.Chat.Items[host.Chat.Find.Current!.ItemIndex]);

            var retries = 0;
            using var retry = ReactiveUI.Reactive.ReactiveCommand.Create(() => { retries++; });
            host.Chat.WorkspaceNotice = SessionConnectionPresentation.Failed(retry);
            host.Settle();
            Click(host, banner.GetVisualDescendants().OfType<Button>().Single(b => b is { IsEffectivelyVisible: true, Content: "Retry" }));
            await Assert.That(retries).IsEqualTo(1);
            await Assert.That(host.Chat.Find.Query).IsEqualTo("needle");
            await Assert.That(find.IsEffectivelyVisible).IsTrue();

            input.Focus();
            host.PressEnter(RawInputModifiers.None);
            host.Settle();
            await Assert.That(host.Chat.Find.CurrentIndex).IsEqualTo(first);
        } finally {
            await host.CloseAsync();
        }
    });

    /// Pins that leaving a session and coming back, whether the view is swapped to another chat or
    /// taken out of the window, keeps the search open on the match the reader was at.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_open_search_survives_leaving_the_session_and_coming_back() => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            var lines = new[] { Reply("The needle is up here.") }
                .Concat(Enumerable.Repeat(UserLine, 80))
                .Concat([Reply("And a needle down here.")]).ToArray();
            await host.LoadAsync(Tmp.CreateFile("find.jsonl", lines));
            var summary = host.View.FindControl<TextBlock>("FindSummary")!;
            host.View.OpenFind();
            host.Window.KeyTextInput("needle");
            host.Settle();
            host.View.StepFind(backwards: true);
            host.Settle();
            await Assert.That(summary.Text).IsEqualTo("1 of 2");

            async Task AssertIntact() {
                await Assert.That(host.View.FindControl<Border>("FindBar")!.IsVisible).IsTrue();
                await Assert.That(host.View.FindControl<TextBox>("FindInput")!.Text).IsEqualTo("needle");
                await Assert.That(summary.Text).IsEqualTo("1 of 2");
                var marks = host.View.GetVisualDescendants().OfType<MarkdownView>()
                    .Where(v => v.CurrentFindForTesting >= 0)
                    .ToList();
                await Assert.That(marks.Count).IsEqualTo(1);
                await Assert.That(marks[0].DataContext).IsSameReferenceAs(host.Chat.Items[0]);
                var at = marks[0].TranslatePoint(marks[0].FindMatchBounds(0)!.Value.Center, host.Scroll)!.Value;
                await Assert.That(at.Y).IsBetween(0, host.Scroll.Viewport.Height);
            }

            host.View.DataContext = null;
            host.Settle();
            host.View.DataContext = host.Chat;
            host.Settle();
            await AssertIntact();

            host.Window.Content = null;
            host.Settle();
            host.Window.Content = host.View;
            host.Settle();
            await AssertIntact();

            host.View.StepFind(backwards: false);
            host.Settle();
            await Assert.That(summary.Text).IsEqualTo("2 of 2");
            await Assert.That(CurrentMark(host)?.DataContext).IsSameReferenceAs(host.Chat.Items[^1]);
        } finally {
            await host.CloseAsync();
        }
    });

    static string Reply(string text) => "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"" + text + "\"}]}}";

    /// Pins the rail's round trip: navigating away tears the chat down, and the one built on return
    /// reopens the search on the match the reader left.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_search_left_open_comes_back_with_the_session() => RunOnUiAsync(async () => {
        var memory = new ChatFindMemory();
        var lines = new[] { Reply("The needle is up here.") }
            .Concat(Enumerable.Repeat(UserLine, 80))
            .Concat([Reply("And a needle down here.")]).ToArray();
        var path = Tmp.CreateFile("find.jsonl", lines);
        var first = new Host(findMemory: memory);
        try {
            await first.LoadAsync(path);
            first.View.OpenFind();
            first.Window.KeyTextInput("needle");
            first.Settle();
            first.View.StepFind(backwards: true);
            first.Settle();
            await Assert.That(first.View.FindControl<TextBlock>("FindSummary")!.Text).IsEqualTo("1 of 2");
        } finally {
            await first.CloseAsync();
        }

        var back = new Host(findMemory: memory);
        try {
            await back.LoadAsync(path);
            back.Settle();
            await Assert.That(back.View.FindControl<Border>("FindBar")!.IsVisible).IsTrue();
            await Assert.That(back.View.FindControl<TextBox>("FindInput")!.Text).IsEqualTo("needle");
            await Assert.That(back.View.FindControl<TextBlock>("FindSummary")!.Text).IsEqualTo("1 of 2");
            var mark = CurrentMark(back);
            await Assert.That(mark?.DataContext).IsSameReferenceAs(back.Chat.Items[0]);
            var at = mark!.TranslatePoint(mark.FindMatchBounds(0)!.Value.Center, back.Scroll)!.Value;
            await Assert.That(at.Y).IsBetween(0, back.Scroll.Viewport.Height);
        } finally {
            await back.CloseAsync();
        }
    });

    /// Pins that stepping to a match already in full view moves only the mark, not the transcript.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Stepping_to_a_match_in_view_leaves_the_scroll_where_it_is() => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            var lines = Enumerable.Repeat(UserLine, 40)
                .Concat([Reply("One needle here."), Reply("Another needle just below.")])
                .Concat(Enumerable.Repeat(UserLine, 40)).ToArray();
            await host.LoadAsync(Tmp.CreateFile("near.jsonl", lines));
            host.View.OpenFind();
            host.Window.KeyTextInput("needle");
            host.Settle();
            var first = CurrentMark(host);
            await Assert.That(first).IsNotNull();
            var offset = host.Scroll.Offset.Y;
            await Assert.That(offset).IsLessThan(Math.Max(0, host.Scroll.Extent.Height - host.Scroll.Viewport.Height));

            host.View.StepFind(backwards: false);
            host.Settle();

            var second = CurrentMark(host);
            await Assert.That(second).IsNotNull();
            await Assert.That(second).IsNotSameReferenceAs(first);
            await Assert.That(host.Scroll.Offset.Y).IsEqualTo(offset);
        } finally {
            await host.CloseAsync();
        }
    });

    static MarkdownView? CurrentMark(Host host) =>
        host.View.GetVisualDescendants().OfType<MarkdownView>().FirstOrDefault(view => view.CurrentFindForTesting >= 0);

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_unresolved_tool_renders_a_neutral_status_when_its_session_ends() => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            var path = Tmp.CreateFile("unresolved.jsonl", [ToolCallLine]);
            await host.LoadAsync(path);
            var call = OnlyGroup(host).Calls.Single();
            call.Toggle();
            host.Settle();
            var running = host.View.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("toolRunning"));
            await Assert.That(running.IsEffectivelyVisible).IsTrue();

            host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with { TranscriptPath = path, Status = "Completed" });
            host.Settle();

            await Assert.That(running.IsEffectivelyVisible).IsFalse();
            await Assert.That(PulseClock.GetIsActive(running)).IsFalse();
            var neutral = host.View.GetVisualDescendants().OfType<Border>().SingleOrDefault(b => b.Name == "ToolUnknownStatusPill");
            await Assert.That(neutral).IsNotNull();
            await Assert.That(neutral!.IsEffectivelyVisible).IsTrue();
            var text = host.View.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
            await Assert.That(text).Contains("Outcome unknown");
            await Assert.That(text).Contains("No result was recorded");
        } finally { await host.CloseAsync(); }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_usage_limit_question_renders_its_choices_and_a_choice_sends_the_digit() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("limit.jsonl", [UserLine]);
            var client = await host.AttachAsync(path);
            var notice = new UsageLimitNoticeDto(UsageLimitKinds.Blocked, "You've hit your session limit · resets 3:10pm",
                "What do you want to do?", [
                    new(1, "Stop and wait for limit to reset"),
                    new(2, "Wait here, then continue automatically shortly"),
                    new(3, "Ask your admin for more usage"),
                ]);
            try {
                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                    TranscriptPath = path, Status = "Running", UsageLimit = notice,
                });
                await (host.Chat.PendingReadForTesting ?? Task.CompletedTask);
                host.Settle();

                var card = host.View.FindControl<Border>("TerminalMenuCard");
                await Assert.That(card!.IsVisible).IsTrue();
                await Assert.That(host.Composer.IsEnabled).IsFalse();
                var labels = host.View.GetVisualDescendants().OfType<TextBlock>()
                    .Select(t => t.Text)
                    .Where(t => t?.StartsWith("Stop", StringComparison.Ordinal) == true
                        || t?.StartsWith("Wait here", StringComparison.Ordinal) == true
                        || t?.StartsWith("Ask your admin", StringComparison.Ordinal) == true)
                    .ToArray();
                await Assert.That(labels).Count().IsEqualTo(3);

                await host.Chat.TerminalMenuChoices[2].Choose.Execute().ToTask();
                host.Settle();
                await Assert.That(client.SentInput.Any(bytes => bytes is [(byte)'3'])).IsTrue();
            } finally { await host.CloseAsync(); }
        });
    }

    /// A dialog whose choices could not be read is answered in the terminal: Close comes first and
    /// Open Terminal second, and the message box is out of the way until it closes.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_unread_terminal_dialog_offers_close_then_open_terminal_and_sets_the_composer_aside() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("unread-dialog.jsonl", [UserLine]);
            var client = await host.AttachAsync(path);
            var agent = Agent("a1", "claude", hasTerminal: true) with {
                TranscriptPath = path, Status = "Running",
                TerminalDialog = new TerminalDialogDto("", "", [], -1, "Bash command\nDo you want to proceed?"),
            };
            try {
                host.Daemon.Agents.AddOrUpdate(agent);
                host.Settle();

                var card = host.View.FindControl<Border>("TerminalMenuCard")!;
                var actions = card.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).Select(b => b.Name ?? "").ToArray();
                await Assert.That(actions).IsEquivalentTo(new[] { "TerminalMenuClose", "TerminalMenuOpenTerminal" }, CollectionOrdering.Matching);
                await Assert.That(host.Composer.IsEffectivelyVisible).IsFalse();

                Click(host, host.View.FindControl<Button>("TerminalMenuClose")!);
                await WaitUntilAsync(() => client.SentInput.Any(bytes => bytes is [0x1b]), what: "escape written");

                host.Daemon.Agents.AddOrUpdate(agent with { TerminalDialog = null });
                host.Settle();
                await Assert.That(host.Composer.IsEffectivelyVisible).IsTrue();
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_ended_session_hides_stale_terminal_controls_and_shows_the_ended_hint() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("ended-dialog.jsonl", [UserLine]);
            await host.AttachAsync(path);
            var opened = false;
            host.Chat.ShowTerminal = () => opened = true;
            var agent = Agent("a1", "claude", hasTerminal: true) with {
                TranscriptPath = path, Status = "Running",
                TerminalDialog = new TerminalDialogDto("", "", [], -1, "Choose an MCP server"),
            };
            try {
                host.Daemon.Agents.AddOrUpdate(agent);
                host.Settle();
                var openTerminal = host.View.FindControl<Button>("TerminalMenuOpenTerminal")!;
                await Assert.That(openTerminal.IsEffectivelyVisible).IsTrue();
                Click(host, openTerminal);
                await Assert.That(opened).IsTrue();

                host.Daemon.Agents.AddOrUpdate(agent with { Status = "Completed" });
                host.Settle();

                await Assert.That(host.Composer.IsEffectivelyVisible).IsFalse();
                await Assert.That(host.View.FindControl<Border>("ComposerCard")!.IsEffectivelyVisible).IsFalse();
                await Assert.That(openTerminal.IsEffectivelyVisible).IsFalse();
                await Assert.That(openTerminal.Focus()).IsFalse();
                var hint = host.View.FindControl<TextBlock>("EndedComposerHint")!;
                await Assert.That(hint.IsEffectivelyVisible).IsTrue();
                await Assert.That(AutomationProperties.GetName(hint)).IsEqualTo("This session has ended");
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_session_no_restart_resumed_says_why_in_the_composers_place_and_marks_it_interrupted() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("interrupted.jsonl", [UserLine]);
            await host.AttachAsync(path);
            var agent = Agent("a1", "claude", hasTerminal: true) with { TranscriptPath = path, Status = "Running" };
            try {
                host.Daemon.Agents.AddOrUpdate(agent);
                host.Settle();
                var card = host.View.FindControl<Border>("EndedComposerCard")!;
                var mark = host.View.FindControl<Control>("EndedComposerInterruptedMark")!;
                await Assert.That(card.IsEffectivelyVisible).IsFalse();

                // An ended tab follows a later status, which is how it settles on an interruption here.
                host.Daemon.Agents.AddOrUpdate(agent with { Status = "Completed" });
                host.Settle();
                await Assert.That(card.IsEffectivelyVisible).IsTrue();
                await Assert.That(mark.IsEffectivelyVisible).IsFalse();

                host.Daemon.Agents.AddOrUpdate(agent with { Status = "Interrupted", Interruption = "worktree_missing" });
                host.Settle();

                await Assert.That(host.View.FindControl<Border>("ComposerCard")!.IsEffectivelyVisible).IsFalse();
                await Assert.That(card.IsEffectivelyVisible).IsTrue();
                var hint = host.View.FindControl<TextBlock>("EndedComposerHint")!;
                await Assert.That(AutomationProperties.GetName(hint)).StartsWith("Not resumed after a daemon restart.");
                await Assert.That(AutomationProperties.GetName(hint)).Contains("Retry with kcap agent resume, or stop");
                await Assert.That(mark.IsEffectivelyVisible).IsTrue();
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_handoff_card_sits_above_the_transcript_and_its_close_button_dismisses_it() => RunOnUiAsync(async () => {
        using var cards = new BehaviorSubject<HandoffOutcomeViewModel?>(null);
        var dismissed = 0;
        cards.OnNext(new HandoffOutcomeViewModel(Cli.Core.Handoff.HandoffOutcomeDto.Refused("s1", "Old", "source_active"), () => {
            dismissed++;
            cards.OnNext(null);
            return Task.CompletedTask;
        }));
        var host = new Host(handoffOutcome: cards);
        try {
            await host.LoadAsync(Tmp.CreateFile("handoff.jsonl", Enumerable.Repeat(UserLine, 80).ToArray()));
            var card = host.View.FindControl<Border>("HandoffOutcomeCard")!;
            var list = host.View.FindControl<ItemsControl>("ChatItems")!;
            var close = host.View.FindControl<Button>("HandoffOutcomeDismiss")!;
            await Assert.That(card.IsEffectivelyVisible).IsTrue();
            var cardBottom = card.TranslatePoint(new Point(0, card.Bounds.Height), host.Window)!.Value.Y;
            await Assert.That(list.TranslatePoint(default, host.Window)!.Value.Y).IsGreaterThanOrEqualTo(cardBottom);
            await Assert.That(AutomationProperties.GetName(close)).IsEqualTo("Dismiss");

            Click(host, close);

            await Assert.That(dismissed).IsEqualTo(1);
            await Assert.That(card.IsVisible).IsFalse();
        } finally { await host.CloseAsync(); }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_account_strip_sits_under_the_composer_card_inside_the_band() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("account.jsonl", [UserLine]);
            try {
                var strip = host.View.FindControl<Border>("AccountStrip")!;
                var card = host.View.FindControl<Border>("ComposerCard")!;
                var band = host.View.FindControl<Border>("ComposerBand")!;
                await Assert.That(strip.IsVisible).IsFalse();

                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                    TranscriptPath = path, AccountDirectory = "/home/me/.claude-work", AccountId = "acc1", AccountLabel = "work",
                });
                await (host.Chat.PendingReadForTesting ?? Task.CompletedTask);
                host.Settle();

                await Assert.That(strip.IsVisible).IsTrue();
                await Assert.That(strip.Parent).IsSameReferenceAs(card.Parent);
                await Assert.That(strip.GetVisualAncestors()).Contains(band);
                var cardBottom = card.TranslatePoint(new Point(0, card.Bounds.Height), host.Window)!.Value.Y;
                await Assert.That(strip.TranslatePoint(default, host.Window)!.Value.Y).IsGreaterThanOrEqualTo(cardBottom);
                var texts = strip.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
                await Assert.That(texts).Contains("work");
                await Assert.That(texts).Contains("/home/me/.claude-work");
                await Assert.That(strip.GetVisualDescendants().OfType<ContentControl>().First().Content).IsNotNull();

                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with { TranscriptPath = path });
                host.Settle();
                await Assert.That(strip.IsVisible).IsFalse();
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_account_strip_leaves_with_the_composer_once_nothing_can_be_sent() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("account-ended.jsonl", [UserLine]);
            await host.AttachAsync(path);
            var agent = Agent("a1", "claude", hasTerminal: true) with {
                TranscriptPath = path, Status = "Running", AccountDirectory = "/home/me/.claude-work", AccountId = "acc1", AccountLabel = "work",
            };
            try {
                var strip = host.View.FindControl<Border>("AccountStrip")!;
                host.Daemon.Agents.AddOrUpdate(agent);
                await (host.Chat.PendingReadForTesting ?? Task.CompletedTask);
                host.Settle();
                await Assert.That(strip.IsEffectivelyVisible).IsTrue();

                host.Daemon.Agents.AddOrUpdate(agent with { Status = "Completed" });
                host.Settle();
                host.Daemon.Agents.AddOrUpdate(agent with { Status = "Interrupted" });
                host.Settle();

                await Assert.That(host.View.FindControl<Border>("EndedComposerCard")!.IsEffectivelyVisible).IsTrue();
                await Assert.That(strip.IsEffectivelyVisible).IsFalse();
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_strip_draws_a_danger_pill_for_a_blocked_account() {
        await RunOnUiAsync(async () => {
            var readings = new BehaviorSubject<Cli.Core.Accounts.AccountsSnapshotDto?>(StripReadings.Snapshot(
                StripReadings.Account("acc1", StripReadings.Blocked(TimeSpan.FromMinutes(65),
                    StripReadings.Window(300, 100, TimeSpan.FromMinutes(65)), StripReadings.Window(10080, 81, TimeSpan.FromDays(3))))));
            var host = new Host(accountReadings: readings);
            var path = Tmp.CreateFile("blocked.jsonl", [UserLine]);
            try {
                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                    TranscriptPath = path, AccountDirectory = StripReadings.Directory, AccountId = "acc1", AccountLabel = "work",
                });
                await (host.Chat.PendingReadForTesting ?? Task.CompletedTask);
                await WaitUntilAsync(() => { host.Settle(); return host.Chat.ShowsAccountUsage; }, what: "the bars");

                var strip = host.View.FindControl<Border>("AccountStrip")!;
                var pill = host.View.FindControl<Border>("AccountStripBlocked")!;
                await Assert.That(pill.IsEffectivelyVisible).IsTrue();
                await Assert.That(pill.GetVisualDescendants().OfType<TextBlock>().Single().Text).IsEqualTo("Limit hit · resets in 1h 05m");
                await Assert.That(host.View.FindControl<TextBlock>("AccountStripDirectory")!.IsEffectivelyVisible).IsFalse();
                await Assert.That(host.View.FindControl<TextBlock>("AccountStripReset")!.IsEffectivelyVisible).IsFalse();
                var shown = strip.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToArray();
                await Assert.That(shown).Contains("100%");
                await Assert.That(shown).Contains("81%");
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_strip_shows_an_exhausted_model_limit_beside_healthy_bars() {
        await RunOnUiAsync(async () => {
            var modelHit = new Cli.Core.Accounts.Readings.AccountReadingDto(1,
                [StripReadings.Window(300, 20, TimeSpan.FromHours(2)), new("claude_opus", 10080, 100, StripReadings.Now + TimeSpan.FromDays(2), StripReadings.Now)],
                null, null,
                new(StripReadings.Now.AddMinutes(-5), null, [new("claude_opus", 10080, StripReadings.Now + TimeSpan.FromDays(2), StripReadings.Now.AddMinutes(-5))]));
            var readings = new BehaviorSubject<Cli.Core.Accounts.AccountsSnapshotDto?>(
                StripReadings.Snapshot(StripReadings.Account("acc1", modelHit)));
            var host = new Host(accountReadings: readings);
            var path = Tmp.CreateFile("model-hit.jsonl", [UserLine]);
            try {
                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                    TranscriptPath = path, AccountDirectory = StripReadings.Directory, AccountId = "acc1", AccountLabel = "work",
                });
                await (host.Chat.PendingReadForTesting ?? Task.CompletedTask);
                await WaitUntilAsync(() => { host.Settle(); return host.Chat.ShowsAccountUsage; }, what: "the bars");

                var perModel = host.View.FindControl<TextBlock>("AccountStripPerModel")!;
                await Assert.That(perModel.IsEffectivelyVisible).IsTrue();
                await Assert.That(perModel.Text).IsEqualTo("+1 per model · 1 hit");
                await Assert.That(host.View.FindControl<Border>("AccountStripBlocked")!.IsEffectivelyVisible).IsFalse();
            } finally { await host.CloseAsync(); }
        });
    }

    /// Pins the two costs a long transcript could impose on the UI thread: one collection
    /// notification for the whole initial load, and containers for the viewport only.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_large_initial_load_is_one_notification_into_a_bounded_number_of_containers() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("big.jsonl", Enumerable.Repeat(UserLine, 5000).ToArray());
            var notifications = 0;
            host.Chat.Items.CollectionChanged += (_, _) => notifications++;

            await host.LoadAsync(path);

            await Assert.That(host.Chat.Items).Count().IsEqualTo(5000);
            await Assert.That(notifications).IsEqualTo(1);
            var items = host.View.FindControl<ItemsControl>("ChatItems")!;
            await Assert.That(items.GetRealizedContainers().Count()).IsLessThan(200);
            await host.CloseAsync();
        });
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [NotInParallel("AvaloniaSession")]
    public Task Scrolling_uneven_history_does_not_reverse_the_scrollbar(bool drag, bool down) => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            var lines = UnevenHistory();
            var path = Tmp.CreateFile("uneven-scroll.jsonl", lines);
            await host.LoadAsync(path);
            var items = host.View.FindControl<ItemsControl>("ChatItems")!;
            if (down) { WheelUp(host); host.Settle(); }
            var direction = down ? 1 : -1;
            var target = drag
                ? (Control)host.Scroll.GetVisualDescendants().OfType<ScrollBar>().Single(bar => bar.Name == "PART_VerticalScrollBar" && ReferenceEquals(bar.TemplatedParent, host.Scroll))
                    .GetVisualDescendants().OfType<Thumb>().Single()
                : items;
            var origin = PresentAndLocate(host, target);
            if (drag) { host.Window.MouseMove(origin); host.Window.MouseDown(origin, MouseButton.Left); }
            var previous = host.Scroll.Offset.Y / (host.Scroll.Extent.Height - host.Scroll.Viewport.Height);
            var reversals = new List<string>();
            var contentJumps = new List<string>();
            var peakRealized = 0;
            var allocated = GC.GetTotalAllocatedBytes();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 80; i++) {
                var middle = host.Scroll.Viewport.Height / 2;
                var reading = drag ? null : items.GetRealizedContainers()
                    .Select(container => (container, top: container.TranslatePoint(default, host.Scroll)?.Y))
                    .Where(row => row.top is { } top && top < host.Scroll.Viewport.Height && top + row.container.Bounds.Height > 0
                        && top <= middle && top + row.container.Bounds.Height > middle)
                    .OrderBy(row => Math.Max(0, Math.Max(row.top!.Value - middle, middle - row.top.Value - row.container.Bounds.Height)))
                    .Select(row => row.container)
                    .FirstOrDefault();
                var readingItem = reading?.DataContext;
                var beforeY = reading?.TranslatePoint(default, host.Scroll)?.Y;
                if (drag) host.Window.MouseMove(origin + new Vector(0, direction * (i + 1) * 2), RawInputModifiers.LeftMouseButton);
                else host.Window.MouseWheel(origin, new Vector(0, -direction));
                if (drag && i == 79) host.Window.MouseUp(origin + new Vector(0, direction * 160), MouseButton.Left);
                host.Settle();
                if (!drag) {
                    var after = readingItem is null ? null : items.ContainerFromItem(readingItem);
                    var shift = (after?.TranslatePoint(default, host.Scroll)?.Y - beforeY) * -direction;
                    if (!ReferenceEquals(after, reading) || shift is null or < -1 or > 75)
                        contentJumps.Add($"step {i}: reading row moved {shift:F1}px or was recycled");
                }
                var current = host.Scroll.Offset.Y / (host.Scroll.Extent.Height - host.Scroll.Viewport.Height);
                if ((current - previous) * direction < -0.005) reversals.Add($"step {i}: {previous:F4} -> {current:F4}");
                previous = current;
                peakRealized = Math.Max(peakRealized, items.GetRealizedContainers().Count());
            }
            watch.Stop();
            allocated = GC.GetTotalAllocatedBytes() - allocated;
            Console.WriteLine($"CHAT_SCROLL drag={drag} down={down} steps=80 elapsed_ms={watch.Elapsed.TotalMilliseconds:F2} allocated_bytes={allocated} peak_realized={peakRealized} reversals={reversals.Count} content_jumps={contentJumps.Count} {string.Join("; ", reversals.Concat(contentJumps))}");
            await Assert.That(reversals).IsEmpty();
            await Assert.That(contentJumps).IsEmpty();
            if (down) await Assert.That(previous).IsGreaterThan(0.01);
            else await Assert.That(previous).IsLessThan(0.99);
            await Assert.That(peakRealized).IsLessThan(80);
            await Assert.That(host.AtBottom()).IsFalse();
            if (!drag)
                for (var frame = 0; frame < 30; frame++) {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    host.Settle();
                }
            var offset = host.Scroll.Offset.Y;
            await host.AppendAndTickAsync(path, 5);
            await Assert.That(Math.Abs(host.Scroll.Offset.Y - offset)).IsLessThan(2);
        } finally { await host.CloseAsync(); }
    });

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel("AvaloniaSession")]
    public Task Resizing_uneven_history_preserves_the_readers_visible_row(bool lane) => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            // Room for the lane to narrow above the message minimum, and paragraphs that rewrap when it does.
            if (lane) {
                host.Window.Width = 1600;
                host.View.ColumnSizing.UseLayout(PaneLayout.ChatColumnDefaultFraction, 1100);
            }
            var lines = UnevenHistory(lane ? 4 : 1);
            var path = Tmp.CreateFile("resize-scroll.jsonl", lines);
            await host.LoadAsync(path);
            var items = host.View.FindControl<ItemsControl>("ChatItems")!;
            var center = PresentAndLocate(host, items);
            for (var i = 0; i < 40; i++) {
                host.Window.MouseWheel(center, new Vector(0, 1));
                host.Settle();
            }
            // A frame's step scales with the wall-clock time since the last one, so back-to-back
            // ticks can leave the wheel still moving; the resize's frame would then scroll the reader.
            for (var frame = 0; host.View.IsSmoothScrolling; frame++) {
                if (frame == 500) throw new InvalidOperationException("The wheel scroll never settled.");
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                host.Settle();
            }
            var row = items.ItemsPanelRoot!.FindAncestorOfType<IScrollAnchorProvider>()!.CurrentAnchor
                ?? throw new InvalidOperationException("The scrolled chat has no anchor.");
            var item = row.DataContext!;
            var beforeY = row.TranslatePoint(default, host.Scroll)!.Value.Y;
            var heights = items.GetRealizedContainers().ToDictionary(container => container.DataContext!, container => container.Bounds.Height);
            if (lane) host.View.ColumnSizing.UseLayout(PaneLayout.ChatColumnDefaultFraction, PaneLayout.ChatMessageMinWidth);
            else host.Window.Width = 360;
            host.Settle();
            await Assert.That(heights.Any(entry => items.ContainerFromItem(entry.Key) is { } container && Math.Abs(container.Bounds.Height - entry.Value) > 20)).IsTrue();
            var ordered = items.Items.Cast<object>().Select(items.ContainerFromItem).OfType<Control>().ToArray();
            for (var i = 1; i < ordered.Length; i++)
                await Assert.That(Math.Abs(ordered[i].Bounds.Top - ordered[i - 1].Bounds.Bottom)).IsLessThan(0.5);
            await Assert.That(items.ContainerFromItem(item)).IsSameReferenceAs(row);
            await Assert.That(Math.Abs(row.TranslatePoint(default, host.Scroll)!.Value.Y - beforeY)).IsLessThan(2);
            await Assert.That(host.AtBottom()).IsFalse();
            var offset = host.Scroll.Offset.Y;
            await host.AppendAndTickAsync(path, 5);
            await Assert.That(Math.Abs(host.Scroll.Offset.Y - offset)).IsLessThan(2);
        } finally { await host.CloseAsync(); }
    });

    /// The column keeps its share of the window and the agent's lane its width. The edge handles drag
    /// the column about the centre, the lane handle the lane's right edge; the composer follows the
    /// column, a user turn keeps to its right edge, and an agent's row starts past the topic rail's gutter.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Dragging_the_chat_handles_resizes_the_column_and_the_agents_lane() => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            host.Window.Width = 1400;
            await host.LoadAsync(Tmp.CreateFile("column.jsonl", [UserLine, AssistantLinkLine]));
            var items = host.View.FindControl<ItemsControl>("ChatItems")!;
            var presenter = host.View.GetVisualDescendants().OfType<ItemsPresenter>().Single(p => p.Name == "PART_ItemsPresenter");
            var composer = host.View.FindControl<Grid>("ComposerColumn")!;
            var bubble = host.View.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("userTurn"));
            Control AgentRow() => items.ContainerFromItem(host.Chat.Items.OfType<AssistantTextItem>().Single())!;
            double Left(Control c) => c.TranslatePoint(default, host.View)!.Value.X;
            double Right(Control c) => Left(c) + c.Bounds.Width;
            double Centre(Control c) => Left(c) + c.Bounds.Width / 2;
            async Task LaidOut(double column, double lane, double window) {
                await Assert.That(presenter.Bounds.Width).IsEqualTo(column).Within(1);
                await Assert.That(composer.Bounds.Width).IsEqualTo(column).Within(1);
                await Assert.That(Centre(presenter)).IsEqualTo(window / 2).Within(1);
                await Assert.That(Right(bubble)).IsEqualTo(Right(presenter)).Within(1);
                await Assert.That(Left(AgentRow())).IsEqualTo(Left(presenter) + ChatVirtualizingPanel.RailWidth).Within(1);
                await Assert.That(Right(AgentRow())).IsEqualTo(Left(presenter) + lane).Within(1);
            }
            void Drag(string name, double dx) {
                var start = PresentAndLocate(host, host.View.FindControl<Border>(name)!);
                host.Window.MouseMove(start);
                host.Window.MouseDown(start, MouseButton.Left);
                host.Window.MouseMove(start + new Point(dx, 0));
                host.Window.MouseUp(start + new Point(dx, 0), MouseButton.Left);
                host.Settle();
            }
            const double message = PaneLayout.ChatMessageMinWidth;
            var column = 1400 * PaneLayout.ChatColumnDefaultFraction;
            await LaidOut(column, message, 1400);

            Drag("ChatLaneHandle", 200);
            const double lane = message + 200;
            await LaidOut(column, lane, 1400);

            Drag("ChatColumnRightHandle", 100);
            column += 200;
            await LaidOut(column, lane, 1400);

            // The lane keeps its width as the window changes, giving way only to a narrower column.
            host.Window.Width = 1000;
            host.Settle();
            await LaidOut(column / 1400 * 1000, lane, 1000);
            host.Window.Width = 700;
            host.Settle();
            await LaidOut(700 - PaneLayout.ChatMessageGutters, 700 - PaneLayout.ChatMessageGutters, 700);
            host.Window.Width = 1400;
            host.Settle();
            await LaidOut(column, lane, 1400);

            // A full-width lane leaves the column's right edge to the column's handle.
            var wide = column;
            Drag("ChatLaneHandle", 5000);
            await LaidOut(wide, wide, 1400);
            Drag("ChatColumnRightHandle", -50);
            wide -= 100;
            await LaidOut(wide, wide, 1400);

            // Neither drags narrower than an agent's message was before the column.
            Drag("ChatLaneHandle", -5000);
            await LaidOut(wide, message, 1400);
            Drag("ChatColumnLeftHandle", 5000);
            await LaidOut(message, message, 1400);

            // Nor does a narrow window shrink them below that: the column takes the chat less its gutters.
            host.Window.Width = 600;
            host.Settle();
            await LaidOut(600 - PaneLayout.ChatMessageGutters, 600 - PaneLayout.ChatMessageGutters, 600);
        } finally { await host.CloseAsync(); }
    });

    /// The lane handle takes the pointer beside the agent's messages but yields it to a user message
    /// it crosses, so the message's text stays selectable.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_lane_handle_lets_the_pointer_through_to_a_user_message() => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            host.Window.Width = 1400;
            await host.LoadAsync(Tmp.CreateFile("lane-yield.jsonl", [UserLine, AssistantLinkLine]));
            var handle = host.View.FindControl<Border>("ChatLaneHandle")!;
            var start = PresentAndLocate(host, handle);
            // At full width the lane's handle sits inside the column's right edge, where a user turn ends.
            host.Window.MouseMove(start);
            host.Window.MouseDown(start, MouseButton.Left);
            host.Window.MouseMove(start + new Point(5000, 0));
            host.Window.MouseUp(start + new Point(5000, 0), MouseButton.Left);
            var x = PresentAndLocate(host, handle).X;
            var bubble = host.View.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("userTurn"));
            var items = host.View.FindControl<ItemsControl>("ChatItems")!;
            var agentRow = items.ContainerFromItem(host.Chat.Items.OfType<AssistantTextItem>().Single())!;
            double MiddleY(Control c) => c.TranslatePoint(new Point(0, c.Bounds.Height / 2), host.Window)!.Value.Y;
            await Assert.That(bubble.TranslatePoint(new Point(bubble.Bounds.Width, 0), host.Window)!.Value.X).IsGreaterThan(x);

            var overBubble = host.Window.InputHitTest(new Point(x, MiddleY(bubble))) as Visual;
            await Assert.That(overBubble).IsNotNull();
            await Assert.That(overBubble!.GetSelfAndVisualAncestors().Contains(bubble)).IsTrue();
            await Assert.That(host.Window.InputHitTest(new Point(x, MiddleY(agentRow)))).IsSameReferenceAs(handle);
        } finally { await host.CloseAsync(); }
    });

    [Test]
    [Arguments("ChatColumnLeftHandle")]
    [Arguments("ChatColumnRightHandle")]
    [Arguments("ChatLaneHandle")]
    [NotInParallel("AvaloniaSession")]
    public Task A_wheel_over_a_resize_handle_scrolls_the_chat(string name) => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            await host.LoadAsync(Tmp.CreateFile("handle-wheel.jsonl", Enumerable.Repeat(UserLine, 40).ToArray()));
            var at = PresentAndLocate(host, host.View.FindControl<Border>(name)!);
            var before = host.Scroll.Offset.Y;
            host.Window.MouseWheel(at, new Vector(0, 1));
            for (var frame = 0; frame < 30; frame++) {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                host.Settle();
            }
            await Assert.That(host.Scroll.Offset.Y).IsLessThan(before - 5);
        } finally { await host.CloseAsync(); }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Wheel_notches_interpolate_across_animation_frames() => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            var path = Tmp.CreateFile("smooth-wheel.jsonl", Enumerable.Repeat(UserLine, 40).ToArray());
            await host.LoadAsync(path);
            var items = host.View.FindControl<ItemsControl>("ChatItems")!;
            var markdown = host.View.GetVisualDescendants().OfType<MarkdownView>()
                .First(view => view.TranslatePoint(default, host.Scroll) is { Y: >= 0 } point
                    && point.Y < host.Scroll.Viewport.Height);
            var center = PresentAndLocate(host, markdown);
            var bottomRow = items.GetRealizedContainers().MaxBy(c => c.Bounds.Bottom)!;
            var startY = bottomRow.TranslatePoint(default, host.Scroll)!.Value.Y;
            Action<TimeSpan>? pending = null;
            host.View.RequestSmoothFrame = (_, frame) => pending = frame;

            host.Window.MouseWheel(center, new Vector(0, 1));
            host.Settle();
            var firstY = bottomRow.TranslatePoint(default, host.Scroll)!.Value.Y;
            await Assert.That(firstY - startY).IsGreaterThan(5).And.IsLessThan(45);

            var ys = new List<double> { firstY };
            for (var frame = 1; frame <= 30; frame++) {
                var next = pending;
                pending = null;
                next?.Invoke(TimeSpan.FromSeconds(frame / 60.0));
                host.Settle();
                ys.Add(bottomRow.TranslatePoint(default, host.Scroll)!.Value.Y);
            }
            for (var i = 1; i < ys.Count; i++)
                await Assert.That(ys[i]).IsGreaterThanOrEqualTo(ys[i - 1] - 0.01);
            await Assert.That(ys[^1] - startY).IsGreaterThan(49).And.IsLessThan(51);
            await Assert.That(ys.Distinct().Count()).IsGreaterThanOrEqualTo(4);
        } finally { await host.CloseAsync(); }
    });

    /// Pins follow-tail's whole contract: it tracks the bottom, leaves a reader who scrolled up
    /// where they are, and does not follow an append that lands in the same layout pass as the
    /// reader's scroll.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Follow_tail_tracks_the_bottom_and_leaves_a_scrolled_up_reader_alone() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("t.jsonl", Enumerable.Repeat(UserLine, 60).ToArray());
            await host.LoadAsync(path);
            await Assert.That(host.AtBottom()).IsTrue();

            await host.AppendAndTickAsync(path, 20);
            Dispatcher.UIThread.RunJobs();
            host.Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(host.AtBottom()).IsTrue();

            WheelUp(host);
            host.Settle();
            await Assert.That(host.Scroll.Offset.Y).IsEqualTo(0);
            await host.AppendAndTickAsync(path, 20);
            Dispatcher.UIThread.RunJobs();
            host.Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(host.Scroll.Offset.Y).IsEqualTo(0);

            // At the bottom, append, then wheel up before the layout pass runs: the one change
            // carries both, and the reader's gesture wins.
            host.Scroll.ScrollToEnd();
            host.Window.UpdateLayout();
            await Assert.That(host.AtBottom()).IsTrue();
            void ScrollUp(object? sender, NotifyCollectionChangedEventArgs e) => WheelUp(host);
            host.Chat.Items.CollectionChanged += ScrollUp;
            await host.AppendAndTickAsync(path, 20);
            host.Chat.Items.CollectionChanged -= ScrollUp;
            Dispatcher.UIThread.RunJobs();
            host.Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(host.Scroll.Offset.Y).IsEqualTo(0);
            await host.CloseAsync();
        });
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [NotInParallel("AvaloniaSession")]
    public async Task Follow_tail_resumes_after_a_selection_is_cleared_or_hidden(bool collapse, bool appendWhileSelected) {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var path = Tmp.CreateFile("selection.jsonl", Enumerable.Repeat(UserLine, 20).Append(ThinkingLine).ToArray());
                await host.LoadAsync(path);
                var markdown = host.View.GetVisualDescendants().OfType<MarkdownView>()
                    .Single(v => v.Classes.Contains("thinking"));
                PresentAndLocate(host, markdown);
                var block = markdown.GetVisualDescendants().OfType<TextBlock>()
                    .First(t => MarkdownViewHarness.Reads(t) == "weighing it");
                Point At(int index) {
                    var glyph = block.TextLayout.HitTestTextPosition(index);
                    return block.TranslatePoint(new Point(glyph.X + 1, glyph.Height / 2), host.Window)!.Value;
                }
                var start = At(0);
                var end = At(6);
                host.Window.MouseMove(start);
                host.Window.MouseDown(start, MouseButton.Left);
                host.Window.MouseMove(start + new Vector(0.1, 0), RawInputModifiers.LeftMouseButton);
                await Assert.That(markdown.HasSelection).IsFalse();
                await Assert.That(host.View.CanPreserveReadingPosition).IsFalse();
                host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                host.Window.MouseUp(end, MouseButton.Left);
                host.Settle();
                await Assert.That(markdown.HasSelection).IsTrue();
                await Assert.That(host.View.CanPreserveReadingPosition).IsTrue();
                await Assert.That(host.AtBottom()).IsTrue();

                if (appendWhileSelected) {
                    var offset = host.Scroll.Offset.Y;
                    await host.AppendAndTickAsync(path, 2);
                    host.Settle();
                    await Assert.That(host.Scroll.Offset.Y).IsEqualTo(offset);
                    await Assert.That(host.AtBottom()).IsFalse();
                    await Assert.That(markdown.HasSelection).IsTrue();
                }
                if (collapse) {
                    var summary = host.View.GetVisualDescendants().OfType<Button>()
                        .Single(b => b.Classes.Contains("thinkingSummary"));
                    // A click in the transcript, the summary's included, clears its text range.
                    Click(host, summary);
                    await Assert.That(markdown.HasSelection).IsFalse();
                    await Assert.That(markdown.IsEffectivelyVisible).IsFalse();
                    Action<TimeSpan>? pendingFrame = null;
                    host.View.RequestSmoothFrame = (_, frame) => pendingFrame = frame;
                    var timestamp = TimeSpan.FromSeconds(1);
                    void Wheel(double delta) {
                        host.Window.MouseWheel(PresentAndLocate(host, host.View.FindControl<ItemsControl>("ChatItems")!), new Vector(0, delta));
                        host.Settle();
                        for (var i = 0; i < 100 && pendingFrame is { } frame; i++) {
                            pendingFrame = null;
                            timestamp += TimeSpan.FromMilliseconds(16);
                            frame(timestamp);
                            host.Settle();
                        }
                    }
                    Wheel(100_000);
                    await Assert.That(host.Scroll.Offset.Y).IsEqualTo(0);
                    Wheel(-100_000);
                    await Assert.That(host.AtBottom()).IsTrue();
                    await Assert.That(host.View.CanPreserveReadingPosition).IsFalse();
                } else {
                    PresentAndLocate(host, markdown);
                    var clear = At(9);
                    host.Window.MouseMove(clear);
                    host.Window.MouseDown(clear, MouseButton.Left);
                    host.Window.MouseUp(clear, MouseButton.Left);
                    host.Settle();
                    await Assert.That(markdown.HasSelection).IsFalse();
                    await Assert.That(host.View.CanPreserveReadingPosition).IsEqualTo(appendWhileSelected);
                    if (appendWhileSelected) {
                        host.Scroll.ScrollToEnd();
                        host.Settle();
                    }
                }
                await host.AppendAndTickAsync(path, 10);
                host.Settle();
                await Assert.That(host.AtBottom()).IsTrue();
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [NotInParallel("AvaloniaSession")]
    public async Task A_drag_from_a_messages_left_margin_selects_text(bool user, bool rowPadding) {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var line = user ? UserLine.Replace("hello", "hello world")
                    : """{"type":"assistant","message":{"content":[{"type":"text","text":"hello world"}]}}""";
                var path = Tmp.CreateFile("margin-selection.jsonl", [line]);
                await host.LoadAsync(path);
                var markdown = host.View.GetVisualDescendants().OfType<MarkdownView>().Single(v => v.Text == "hello world");
                PresentAndLocate(host, markdown);
                var block = MarkdownViewHarness.Paragraphs(markdown).Single();
                var first = block.TextLayout.HitTestTextPosition(0);
                var last = block.TextLayout.HitTestTextPosition(10);
                // Clear of the column's resize handle, which takes the 8px beside an agent's text.
                var start = block.TranslatePoint(new Point(-16, first.Height / 2), host.Window)!.Value;
                if (rowPadding) start = new Point(host.Scroll.TranslatePoint(new Point(4, 0), host.Window)!.Value.X, start.Y);
                var end = block.TranslatePoint(new Point(last.X, last.Height / 2), host.Window)!.Value;
                host.Window.MouseMove(start);
                host.Window.MouseDown(start, MouseButton.Left);
                host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                host.Window.MouseUp(end, MouseButton.Left);
                host.Settle();
                await Assert.That(markdown.HasSelection).IsTrue();
                await Assert.That(markdown.IsSelecting).IsFalse();
                await markdown.CopySelectionAsync();
                await Assert.That(await host.Window.Clipboard!.TryGetTextAsync()).IsEqualTo("hello worl");
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_code_padding_selection_holds_the_chat_while_output_arrives() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var code = ThinkingLine.Replace("weighing it", "```\\nhello world\\n```");
                var path = Tmp.CreateFile("padding-selection.jsonl", Enumerable.Repeat(UserLine, 20).Append(code).ToArray());
                await host.LoadAsync(path);
                var markdown = host.View.GetVisualDescendants().OfType<MarkdownView>().Single(v => v.Classes.Contains("thinking"));
                PresentAndLocate(host, markdown);
                var block = markdown.GetVisualDescendants().OfType<TextBlock>().Single(t => MarkdownViewHarness.Reads(t).Contains("hello world", StringComparison.Ordinal));
                var first = block.TextLayout.HitTestTextPosition(0);
                var last = block.TextLayout.HitTestTextPosition(8);
                var start = block.TranslatePoint(new Point(first.X + block.Padding.Left - 8, first.Height / 2 + block.Padding.Top), host.Window)!.Value;
                var end = block.TranslatePoint(new Point(last.X + block.Padding.Left, last.Height / 2 + block.Padding.Top), host.Window)!.Value;
                host.Window.MouseMove(start);
                host.Window.MouseDown(start, MouseButton.Left);
                host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                host.Window.MouseUp(end, MouseButton.Left);
                host.Settle();
                await Assert.That(markdown.HasSelection).IsTrue();
                var offset = host.Scroll.Offset.Y;
                await host.AppendAndTickAsync(path, 2);
                host.Settle();
                await Assert.That(host.Scroll.Offset.Y).IsEqualTo(offset);
                await Assert.That(markdown.HasSelection).IsTrue();
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [NotInParallel("AvaloniaSession")]
    public async Task Selection_tracking_survives_clearing_and_reusing_a_markdown_row(bool plainFallback, bool reuse) {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var thinking = plainFallback
                    ? ThinkingLine.Replace("weighing it", string.Concat(Enumerable.Repeat("> ", 128)) + "x")
                    : ThinkingLine;
                var path = Tmp.CreateFile("tracked-selection.jsonl", Enumerable.Repeat(UserLine, 20).Append(thinking).ToArray());
                await host.LoadAsync(path);
                var markdown = host.View.GetVisualDescendants().OfType<MarkdownView>().Single(v => v.Classes.Contains("thinking"));
                var plain = markdown.Content as SelectableTextBlock;
                if (plainFallback) {
                    await Assert.That(plain).IsNotNull();
                    plain!.SelectionStart = 0;
                    plain.SelectionEnd = 4;
                } else markdown.SelectAll();
                await Assert.That(markdown.HasSelection).IsTrue();
                var offset = host.Scroll.Offset.Y;
                await host.AppendAndTickAsync(path, 2);
                host.Settle();
                await Assert.That(host.Scroll.Offset.Y).IsEqualTo(offset);
                await Assert.That(host.AtBottom()).IsFalse();
                if (reuse) markdown.Text = "replacement";
                else if (plain is not null) plain.ClearSelection();
                else markdown.ClearSelection();
                await Assert.That(markdown.HasSelection).IsFalse();
                host.Settle();
                host.Scroll.ScrollToEnd();
                host.Settle();
                await host.AppendAndTickAsync(path, 4);
                host.Settle();
                await Assert.That(host.AtBottom()).IsTrue();
            } finally { await host.CloseAsync(); }
        });
    }

    /// Picking a send mode from the menu sets it and closes the menu.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_send_menu_sets_the_mode() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var path = Tmp.CreateFile("send-menu.jsonl", Enumerable.Repeat(UserLine, 3).ToArray());
                await host.AttachAsync(path);
                var caret = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SendModeButton");
                var menu = (StackPanel)((Flyout)caret.Flyout!).Content!;

                Click(host, caret);
                await Assert.That(menu.Children.OfType<Button>().Single(b => (string?)b.Content == "End topic").IsEnabled).IsFalse();
                Invoke(menu.Children.OfType<Button>().Single(b => (string?)b.Content == "New topic"));
                host.Settle();
                await Assert.That(host.Chat.SendMode).IsEqualTo(ChatSendMode.NewTopic);
                await Assert.That(caret.Flyout!.IsOpen).IsFalse();
            } finally { await host.CloseAsync(); }
        });
    }

    /// Where topics can be made, Send squares off the side it shares with its mode caret.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Send_and_its_mode_caret_join_as_one_button() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var path = Tmp.CreateFile("send-split.jsonl", Enumerable.Repeat(UserLine, 3).ToArray());
                await host.AttachAsync(path);
                var card = host.View.FindControl<Border>("ComposerCard")!;
                var inner = card.CornerRadius.BottomRight - card.Padding.Right;
                var buttons = host.View.GetVisualDescendants().OfType<Button>().ToList();
                await Assert.That(buttons.Single(b => b.Name == "SendButton").CornerRadius).IsEqualTo(new CornerRadius(inner, 0, 0, inner));
                await Assert.That(buttons.Single(b => b.Name == "SendModeButton").CornerRadius).IsEqualTo(new CornerRadius(0, inner, inner, 0));
            } finally { await host.CloseAsync(); }
        });
    }

    /// A marked message keeps its toggle, lit, and that toggle takes the topic away again; a click
    /// just past the chevron, or at the header's very edge, folds.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_topic_header_icon_removes_the_topic() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var path = Tmp.CreateFile("topic-unmark.jsonl", Enumerable.Repeat(UserLine, 3).ToArray());
                await host.AttachAsync(path);
                var turn = host.Chat.Items.OfType<UserTurnItem>().Last();
                host.Chat.Topics.ToggleChange(turn);
                host.Settle();
                var toggles = host.View.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("topicHere")).ToList();
                await Assert.That(toggles.Count(b => b.IsVisible)).IsEqualTo(3);
                var lit = toggles.Single(b => b.Classes.Contains("on"));
                await Assert.That(lit.DataContext).IsSameReferenceAs(turn);

                var topic = host.Chat.Items.OfType<ChatTopicItem>().Single();
                var chevron = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "TopicToggle")
                    .GetVisualDescendants().OfType<Panel>().First(p => p.Width == 12);
                var pastChevron = chevron.TranslatePoint(new Point(chevron.Bounds.Width + 3, chevron.Bounds.Height / 2), host.Window)!.Value;
                host.Window.MouseDown(pastChevron, MouseButton.Left);
                host.Window.MouseUp(pastChevron, MouseButton.Left);
                host.Settle();
                await Assert.That(topic.IsExpanded).IsFalse();
                topic.ToggleCommand.Execute().Subscribe();
                host.Settle();

                var header = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "TopicToggle");
                var edge = header.TranslatePoint(new Point(2, header.Bounds.Height / 2), host.Window)!.Value;
                host.Window.MouseMove(edge);
                host.Window.MouseDown(edge, MouseButton.Left);
                host.Settle();
                host.Window.MouseUp(edge, MouseButton.Left);
                host.Settle();
                await Assert.That(topic.IsExpanded).IsFalse();
                topic.ToggleCommand.Execute().Subscribe();
                host.Settle();

                Click(host, host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("topicHere") && b.Classes.Contains("on")));
                host.Settle();
                await Assert.That(host.Chat.Items.OfType<ChatTopicItem>()).IsEmpty();
                await Assert.That(turn.StartsTopic).IsFalse();
            } finally { await host.CloseAsync(); }
        });
    }

    /// The header lands above the message, so the chat scrolls by its height, and every row keeps the
    /// rail's space, so the toggle stays under the pointer for a second click; taking the topic away
    /// again leaves it there too. An agent's reply sits at the left, where an indent would show.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_message_topic_toggle_stays_where_it_was_clicked() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                const string reply = """{"type":"assistant","message":{"content":[{"type":"text","text":"Noted."}]}}""";
                await host.LoadAsync(Tmp.CreateFile("topic-in-place.jsonl", Enumerable.Range(0, 40).Select(i => i % 2 == 0 ? UserLine : reply).ToArray()));
                WheelUp(host);
                host.Settle();
                var turn = host.Chat.Items.OfType<AssistantTextItem>().ElementAt(10);
                host.View.FindControl<ItemsControl>("ChatItems")!.ScrollIntoView(turn);
                host.Settle();
                // Mid-viewport: at the top the list keeps its first row still on its own.
                host.Scroll.Offset = new Vector(0, host.Scroll.Offset.Y - host.Scroll.Viewport.Height / 2);
                host.Settle();
                Button Toggle() => host.View.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Classes.Contains("topicHere") && ReferenceEquals(b.DataContext, turn));
                Point At() => Toggle().TranslatePoint(default, host.Scroll)!.Value;
                var prose = host.View.GetVisualDescendants().OfType<MarkdownView>().Single(v => ReferenceEquals(v.DataContext, turn));
                host.Window.MouseMove(prose.TranslatePoint(new Point(4, 4), host.Window)!.Value);
                host.Settle();
                var before = At();

                Click(host, Toggle());
                host.Settle();
                await Assert.That(turn.StartsTopic).IsTrue();
                await Assert.That(Math.Abs(At().Y - before.Y)).IsLessThan(2);
                await Assert.That(Math.Abs(At().X - before.X)).IsLessThan(1);

                Click(host, Toggle());
                host.Settle();
                await Assert.That(turn.StartsTopic).IsFalse();
                await Assert.That(Math.Abs(At().Y - before.Y)).IsLessThan(2);
                await Assert.That(Math.Abs(At().X - before.X)).IsLessThan(1);
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Unfolding_a_topic_at_the_bottom_stays_at_the_bottom() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var path = Tmp.CreateFile("topic-unfold.jsonl", Enumerable.Repeat(UserLine, 30).ToArray());
                await host.AttachAsync(path);
                var turns = host.Chat.Items.OfType<UserTurnItem>().ToList();
                host.Chat.Topics.ToggleChange(turns[0]);
                host.Chat.Topics.ToggleChange(turns[^1]);
                host.Chat.Items.OfType<ChatTopicItem>().First().ToggleCommand.Execute().Subscribe();
                host.Settle();
                await Assert.That(host.AtBottom()).IsTrue();

                var toggle = host.View.GetVisualDescendants().OfType<Button>().First(b => b is { Name: "TopicToggle", DataContext: ChatTopicItem { IsExpanded: false } });
                Click(host, toggle);
                host.Settle();
                host.Settle();
                await Assert.That(host.Chat.Items.Count).IsGreaterThan(2);
                await Assert.That(host.AtBottom()).IsTrue();
            } finally { await host.CloseAsync(); }
        });
    }

    /// A click on a topic's name renames it in place and leaves it open; Enter keeps the new name,
    /// Escape keeps the old one, and neither key reaches the fold button around the field.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Clicking_a_topic_name_renames_it_without_folding_it() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var path = Tmp.CreateFile("topic-rename.jsonl", Enumerable.Repeat(UserLine, 3).ToArray());
                await host.AttachAsync(path);
                host.Chat.Topics.ToggleChange(host.Chat.Items.OfType<UserTurnItem>().First());
                host.Settle();
                var topic = host.Chat.Items.OfType<ChatTopicItem>().Single();
                Button Name() => host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("topicName"));
                TextBox Field() => host.View.GetVisualDescendants().OfType<TextBox>().Single(b => b.Classes.Contains("topicNameField"));

                Click(host, Name());
                host.Settle();
                await Assert.That(topic.IsRenaming).IsTrue();
                await Assert.That(topic.IsExpanded).IsTrue();
                await Assert.That(Field().IsFocused).IsTrue();

                host.Window.KeyTextInput("Retry");
                host.Press(PhysicalKey.Space);
                host.Window.KeyTextInput("policy");
                host.Press(PhysicalKey.Enter);
                await Assert.That(topic.Label).IsEqualTo("Retry policy");
                await Assert.That(topic.IsRenaming).IsFalse();
                await Assert.That(topic.IsExpanded).IsTrue();

                Click(host, Name());
                host.Settle();
                host.Window.KeyTextInput("Something else");
                host.Press(PhysicalKey.Escape);
                await Assert.That(topic.Label).IsEqualTo("Retry policy");
                await Assert.That(topic.IsExpanded).IsTrue();
            } finally { await host.CloseAsync(); }
        });
    }

    /// Picking a topic from the list scrolls its header to the top of the transcript, and stops
    /// following the tail so the next row to land does not take the reader away again.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Revealing_a_topic_scrolls_its_header_to_the_top() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var path = Tmp.CreateFile("topic-reveal.jsonl", Enumerable.Repeat(UserLine, 40).ToArray());
                await host.AttachAsync(path);
                host.Chat.Topics.ToggleChange(host.Chat.Items.OfType<UserTurnItem>().ElementAt(3));
                host.Settle();
                await Assert.That(host.AtBottom()).IsTrue();
                var topic = host.Chat.Topics.All.Single();

                host.Chat.Topics.RevealCommand.Execute(topic).Subscribe();
                host.Settle();
                host.Settle();
                var header = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "TopicToggle");
                var top = header.TranslatePoint(default, host.Scroll)!.Value.Y;
                await Assert.That(top).IsBetween(0, 40);
                await Assert.That(host.AtBottom()).IsFalse();
            } finally { await host.CloseAsync(); }
        });
    }

    /// Right-clicking an item of a list in a message offers to bookmark every item of that list, and a
    /// selection can be bookmarked whole.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Right_clicking_a_list_bookmarks_each_of_its_items() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var path = Tmp.CreateFile("bookmark-list.jsonl", [UserLine,
                    """{"type":"assistant","message":{"content":[{"type":"text","text":"To cover:\n\n1. Lock order\n2. Retry jitter\n3. Logging"}]}}"""]);
                await host.AttachAsync(path);
                var reply = host.View.GetVisualDescendants().OfType<MarkdownView>().Single(v => v.DataContext is AssistantTextItem);
                var item = reply.GetVisualDescendants().OfType<TextBlock>()
                    .First(t => MarkdownViewHarness.Reads(t).EndsWith("Retry jitter", StringComparison.Ordinal));

                var menu = OpenContextMenu(host, reply, item);
                await Assert.That(MenuRow(menu, "Bookmark selection").IsEnabled).IsFalse();
                Invoke(MenuRow(menu, "Bookmark each list item"));
                host.Settle();
                await Assert.That(host.Chat.Bookmarks.All.Select(b => b.Text)).IsEquivalentTo(["Lock order", "Retry jitter", "Logging"]);

                reply.SelectAll();
                menu = OpenContextMenu(host, reply, MarkdownViewHarness.Paragraphs(reply).First());
                await Assert.That(MenuRow(menu, "Bookmark each list item").IsVisible).IsFalse();
                Invoke(MenuRow(menu, "Bookmark selection"));
                host.Settle();
                await Assert.That(host.Chat.Bookmarks.All.Last().Text).StartsWith("To cover:");
            } finally { await host.CloseAsync(); }
        });
    }

    /// A bookmark leads back to its message and selects the text it was taken from, ready to copy, in place of whatever
    /// else was selected; a whole message's bookmark, taken with the message's toggle, selects nothing.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Revealing_a_bookmark_selects_its_text_in_the_message() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var path = Tmp.CreateFile("bookmark-reveal.jsonl", [UserLine,
                    """{"type":"assistant","message":{"content":[{"type":"text","text":"To cover:\n\n1. Lock order\n2. Retry jitter\n3. Logging"}]}}"""]);
                await host.AttachAsync(path);
                var reply = host.View.GetVisualDescendants().OfType<MarkdownView>().Single(v => v.DataContext is AssistantTextItem);
                var viewer = (MarkView.Avalonia.MarkdownViewer)reply.Content!;

                var toggle = host.View.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Classes.Contains("bookmarkHere") && b.DataContext is AssistantTextItem);
                host.Window.MouseMove(PresentAndLocate(host, reply));
                host.Window.MouseMove(PresentAndLocate(host, toggle));
                host.Settle();
                await Assert.That(toggle.Opacity).IsEqualTo(1);
                Click(host, toggle);
                host.Settle();
                var message = host.Chat.Bookmarks.All.Single();
                await Assert.That(message.Text).IsEqualTo("To cover: 1. Lock order 2. Retry jitter 3. Logging");
                await Assert.That(message.Quote).IsNull();
                await Assert.That(toggle.Classes.Contains("on")).IsTrue();

                var item = reply.GetVisualDescendants().OfType<TextBlock>()
                    .First(t => MarkdownViewHarness.Reads(t).EndsWith("Retry jitter", StringComparison.Ordinal));
                Invoke(MenuRow(OpenContextMenu(host, reply, item), "Bookmark each list item"));
                host.Settle();
                var jitter = host.Chat.Bookmarks.All.Single(b => b.Text == "Retry jitter");

                reply.SelectAll();
                host.Composer.Focus();
                host.Chat.Bookmarks.RevealCommand.Execute(jitter).Subscribe();
                host.Settle();
                // A selection from an item's start reads with its marker, as a copy of it would.
                await Assert.That(MarkViewSelection.SelectedText(viewer)).IsEqualTo("2. Retry jitter");
                var copy = Application.Current!.PlatformSettings!.HotkeyConfiguration.Copy[0];
                host.Window.KeyPressQwerty(PhysicalKey.C, (RawInputModifiers)copy.KeyModifiers);
                host.Settle();
                await Assert.That(await host.Window.Clipboard!.TryGetTextAsync()).IsEqualTo("2. Retry jitter");

                host.Chat.Bookmarks.RevealCommand.Execute(message).Subscribe();
                host.Settle();
                await Assert.That(MarkViewSelection.SelectedText(viewer)).IsEmpty();

                Click(host, toggle);
                host.Settle();
                await Assert.That(host.Chat.Bookmarks.All).DoesNotContain(message);
                await Assert.That(toggle.Classes.Contains("on")).IsFalse();

                // Copying comes first, then a rule, then bookmarking.
                var menu = OpenContextMenu(host, reply, item);
                var shown = ((StackPanel)menu.Content!).Children.Where(static child => child.IsVisible)
                    .Select(static child => child is Button { Content: string label } ? label : "—").ToArray();
                await Assert.That(shown).IsEquivalentTo(["Copy selection", "Copy message", "Select all", "—",
                    "Bookmark selection", "Bookmark each list item", "Bookmark message"], CollectionOrdering.Matching);
                Invoke(MenuRow(menu, "Bookmark message"));
                host.Settle();
                await Assert.That(toggle.Classes.Contains("on")).IsTrue();
            } finally { await host.CloseAsync(); }
        });
    }

    /// A chat given nowhere to keep topics and bookmarks offers no way to make them: no message
    /// toggles, no send modes, no bookmark rows in the text menu.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_chat_without_marks_offers_no_topics_or_bookmarks() {
        await RunOnUiAsync(async () => {
            var host = new Host(marks: false);
            try {
                var path = Tmp.CreateFile("no-marks.jsonl", [UserLine,
                    """{"type":"assistant","message":{"content":[{"type":"text","text":"To cover:\n\n1. Lock order\n2. Retry jitter"}]}}"""]);
                await host.AttachAsync(path);
                var buttons = host.View.GetVisualDescendants().OfType<Button>().ToList();
                await Assert.That(buttons.Where(b => b.Classes.Contains("topicHere") || b.Classes.Contains("bookmarkHere"))
                    .Any(b => b.IsEffectivelyVisible)).IsFalse();
                var card = host.View.FindControl<Border>("ComposerCard")!;
                var inner = card.CornerRadius.BottomRight - card.Padding.Right;
                await Assert.That(buttons.Single(b => b.Name == "SendModeButton").IsEffectivelyVisible).IsFalse();
                await Assert.That(buttons.Single(b => b.Name == "SendButton").CornerRadius).IsEqualTo(new CornerRadius(inner));

                var reply = host.View.GetVisualDescendants().OfType<MarkdownView>().Single(v => v.DataContext is AssistantTextItem);
                var item = reply.GetVisualDescendants().OfType<TextBlock>()
                    .First(t => MarkdownViewHarness.Reads(t).EndsWith("Retry jitter", StringComparison.Ordinal));
                var menu = OpenContextMenu(host, reply, item);
                await Assert.That(menu.GetVisualDescendants().OfType<Button>()
                    .Any(b => b is { IsEffectivelyVisible: true, Content: string text } && text.StartsWith("Bookmark", StringComparison.Ordinal))).IsFalse();
                await Assert.That(MenuRow(menu, "Select all").IsEffectivelyVisible).IsTrue();
                await Assert.That(((StackPanel)menu.Content!).Children.OfType<Border>().Any(static rule => rule.IsVisible)).IsFalse();
            } finally { await host.CloseAsync(); }
        });
    }

    static FlyoutPresenter OpenContextMenu(Host host, Control owner, Control target) {
        var point = PresentAndLocate(host, target);
        host.Window.MouseMove(point);
        host.Window.MouseDown(point, MouseButton.Right);
        host.Window.MouseUp(point, MouseButton.Right);
        host.Settle();
        return owner.ContextFlyout is Flyout { IsOpen: true, Content: Control { Parent: FlyoutPresenter presenter } }
            ? presenter
            : throw new InvalidOperationException("no flyout opened");
    }

    static Button MenuRow(FlyoutPresenter menu, string label) =>
        menu.GetVisualDescendants().OfType<Button>().Single(b => b.Content is string text && text == label);

    // What a pointer or key press on a row does: its Click handlers, then its command.
    static void Invoke(Button button) =>
        typeof(Button).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(button, null);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel("AvaloniaSession")]
    public async Task Sending_from_a_scrolled_up_chat_resumes_following(bool clickSend) {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var path = Tmp.CreateFile("send-scroll.jsonl", Enumerable.Repeat(UserLine, 40).ToArray());
                await host.AttachAsync(path);
                WheelUp(host);
                host.Settle();
                await Assert.That(host.AtBottom()).IsFalse();
                var markdown = host.View.GetVisualDescendants().OfType<MarkdownView>().First(v => v.IsEffectivelyVisible);
                markdown.SelectAll();
                await Assert.That(markdown.HasSelection).IsTrue();
                host.Type("continue");
                if (clickSend) Click(host, host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SendButton"));
                else host.PressEnter(RawInputModifiers.None);
                host.Time.Advance(CrDelay);
                await host.Terminal.PendingDeliveryForTesting!;
                host.Settle();
                await Assert.That(markdown.HasSelection).IsFalse();
                await Assert.That(host.AtBottom()).IsTrue();
                await host.AppendAndTickAsync(path, 10);
                host.Settle();
                await Assert.That(host.AtBottom()).IsTrue();
            } finally { await host.CloseAsync(); }
        });
    }

    /// The window reuses one view for every session it opens: a reader who scrolled up in one
    /// session must not open the next one scrolled up and off the tail.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_new_session_in_the_same_view_opens_at_the_bottom_and_follows() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                await host.LoadAsync(Tmp.CreateFile("first.jsonl", Enumerable.Repeat(UserLine, 60).ToArray()));
                WheelUp(host);
                host.Settle();
                await Assert.That(host.Scroll.Offset.Y).IsEqualTo(0);

                var next = new Host(show: false);
                try {
                    var nextPath = Tmp.CreateFile("second.jsonl", Enumerable.Repeat(UserLine, 60).ToArray());
                    await next.LoadAsync(nextPath);
                    host.View.DataContext = next.Chat;
                    host.Settle();
                    await Assert.That(host.AtBottom()).IsTrue();
                    var items = host.View.FindControl<ItemsControl>("ChatItems")!;
                    var last = items.ContainerFromItem(next.Chat.Items[^1])!;
                    var lastBottom = last.TranslatePoint(new Point(0, last.Bounds.Height), host.Scroll)!.Value.Y;
                    await Assert.That(Math.Abs(host.Scroll.Viewport.Height - lastBottom)).IsLessThan(40);

                    await next.AppendAndTickAsync(nextPath, 20);
                    host.Settle();
                    await Assert.That(host.AtBottom()).IsTrue();
                } finally { await next.CloseAsync(); }
            } finally { await host.CloseAsync(); }
        });
    }

    /// Pins that the initial load lands the reader at the bottom even when it completes before the
    /// view's first layout pass — an unshown window, and a tab collapsed from the start — so there
    /// is no ScrollViewer to read "was at end" from when the rows arrive.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_initial_load_before_the_first_layout_still_lands_the_reader_at_the_bottom() {
        await RunOnUiAsync(async () => {
            var unshown = new Host(show: false);
            await unshown.LoadAsync(Tmp.CreateFile("unshown.jsonl", Enumerable.Repeat(UserLine, 60).ToArray()));
            await Assert.That(unshown.Chat.Items).Count().IsEqualTo(60);
            await Assert.That(unshown.HasScroll).IsFalse();

            unshown.Show();

            await Assert.That(unshown.AtBottom()).IsTrue();
            await unshown.CloseAsync();

            var collapsed = new Host(show: false);
            collapsed.View.IsVisible = false;
            collapsed.Show();
            await collapsed.LoadAsync(Tmp.CreateFile("hidden.jsonl", Enumerable.Repeat(UserLine, 60).ToArray()));
            await Assert.That(collapsed.HasScroll).IsFalse();

            collapsed.View.IsVisible = true;
            collapsed.Settle();

            await Assert.That(collapsed.AtBottom()).IsTrue();
            await collapsed.CloseAsync();
        });
    }

    /// Pins that appends arriving while the surface is collapsed still leave the reader at the
    /// bottom once it is laid out again — the shape a Chat tab sitting behind the Terminal tab is
    /// in, where the view arms at most one pending scroll however many appends land.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Appends_while_the_surface_is_collapsed_still_land_the_reader_at_the_bottom() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("collapsed.jsonl", Enumerable.Repeat(UserLine, 60).ToArray());
            await host.LoadAsync(path);
            await Assert.That(host.AtBottom()).IsTrue();

            host.View.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            host.Window.UpdateLayout();

            await host.AppendAndTickAsync(path, 20);
            await host.AppendAndTickAsync(path, 20);
            await Assert.That(host.Chat.Items).Count().IsEqualTo(100);

            host.View.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            host.Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            host.Window.UpdateLayout();

            await Assert.That(host.AtBottom()).IsTrue();
            await host.CloseAsync();
        });
    }

    /// Pins the assistant template's one silent binding: a link rendered inside a chat row opens
    /// through the tab's own command, reached across the item boundary, and opens exactly once.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_link_in_an_assistant_row_opens_through_the_tabs_command() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("link.jsonl", Enumerable.Repeat(UserLine, 40).Append(AssistantLinkLine).ToArray());
            await host.LoadAsync(path);

            await Assert.That(host.Chat.Items).Count().IsEqualTo(41);

            var paragraph = host.View.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("markdown-paragraph") && MarkdownViewHarness.Reads(t).Contains("docs", StringComparison.Ordinal));
            var glyph = paragraph.TextLayout.HitTestTextPosition("See ".Length);
            var origin = paragraph.TranslatePoint(new Point(glyph.X + paragraph.Padding.Left + 2, glyph.Y + paragraph.Padding.Top + glyph.Height / 2), host.Window)!.Value;
            host.Window.MouseMove(origin);
            host.Window.MouseDown(origin, MouseButton.Left);
            await host.AppendAndTickAsync(path, 4);
            host.Settle();
            await Assert.That(host.AtBottom()).IsFalse();
            host.Window.MouseUp(origin, MouseButton.Left);
            host.Settle();

            await Assert.That(host.AtBottom()).IsTrue();
            await Assert.That(host.Opener.Opened).IsEquivalentTo(new[] { "https://example.com/docs" });
            await host.CloseAsync();
        });
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [NotInParallel("AvaloniaSession")]
    public Task Follow_tail_resumes_after_a_primary_press(bool releaseOutside, bool loseCapture) => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            var path = Tmp.CreateFile("press-tail.jsonl", Enumerable.Repeat(UserLine, 40).ToArray());
            await host.LoadAsync(path);
            var items = host.View.FindControl<ItemsControl>("ChatItems")!;
            var point = PresentAndLocate(host, items);
            host.Window.MouseMove(point);
            host.Window.MouseDown(point, MouseButton.Left);
            await host.AppendAndTickAsync(path, 4);
            host.Settle();
            await Assert.That(host.AtBottom()).IsFalse();
            host.Window.MouseDown(point, MouseButton.Right, RawInputModifiers.LeftMouseButton);
            host.Window.MouseUp(point, MouseButton.Right, RawInputModifiers.LeftMouseButton);
            await host.AppendAndTickAsync(path, 2);
            host.Settle();
            await Assert.That(host.AtBottom()).IsFalse();
            if (loseCapture) {
                IPointer? pointer = null;
                host.Window.AddHandler(InputElement.PointerMovedEvent, (_, e) => pointer = e.Pointer, RoutingStrategies.Tunnel);
                host.Window.MouseMove(point, RawInputModifiers.LeftMouseButton);
                pointer!.Capture(items);
                pointer.Capture(null);
            } else {
                var release = releaseOutside ? PresentAndLocate(host, host.Composer) : point;
                host.Window.MouseUp(release, MouseButton.Left);
            }
            host.Settle();
            await Assert.That(host.AtBottom()).IsTrue();
            if (loseCapture) host.Window.MouseUp(point, MouseButton.Left);
        } finally { await host.CloseAsync(); }
    });

    /// A labelled row shows its verb phrase beside the detail; once the result lands the same item
    /// renders as a card with the page's name and its actions, and the plain row is gone.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_publish_row_turns_into_a_card_when_its_result_lands() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("pub.jsonl", [PublishCallLine]);
            await host.LoadAsync(path);

            var label = host.View.GetVisualDescendants().OfType<TextBlock>().Single(t => t is { Name: "ToolRowLabel", IsEffectivelyVisible: true });
            var detail = host.View.GetVisualDescendants().OfType<TextBlock>().Single(t => t is { Name: "ToolRowDetail", IsEffectivelyVisible: true, Text: "Retention brief" });
            await Assert.That(label.Text).IsEqualTo("Published page");
            await Assert.That(detail.IsEffectivelyVisible).IsTrue();
            await Assert.That(host.View.GetVisualDescendants().OfType<Control>().Any(c => c is { Name: "ToolCard", IsEffectivelyVisible: true })).IsFalse();

            await host.AppendLinesAndTickAsync(path, PublishResultLine);

            var card = host.View.GetVisualDescendants().OfType<Border>().Single(b => b is { Name: "ToolCard", IsEffectivelyVisible: true });
            var title = host.View.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ToolCardTitle");
            var name = host.View.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ToolCardName");
            var meta = host.View.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ToolCardMeta");
            await Assert.That(title.Text).IsEqualTo("Published page");
            await Assert.That(name.Text).IsEqualTo("Retention brief");
            await Assert.That(name.TranslatePoint(default, host.Window)!.Value.X)
                .IsGreaterThan(title.TranslatePoint(default, host.Window)!.Value.X);
            await Assert.That(meta.TranslatePoint(default, host.Window)!.Value.X)
                .IsEqualTo(title.TranslatePoint(default, host.Window)!.Value.X);
            var openBtn = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToolCardOpen");
            var copyBtn = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToolCardCopyLink");
            var callsList = card.FindAncestorOfType<ItemsControl>()!;
            await Assert.That(callsList.ClipToBounds).IsFalse();
            await Assert.That(openBtn.IsEffectivelyVisible).IsTrue();
            await Assert.That(copyBtn.IsEffectivelyVisible).IsTrue();
            await Assert.That(openBtn.TranslatePoint(default, host.Window)!.Value.X)
                .IsGreaterThan(copyBtn.TranslatePoint(default, host.Window)!.Value.X);
            await Assert.That(ToolRows(host.View).Any(r => r.IsEffectivelyVisible)).IsFalse();
            await host.CloseAsync();
        });
    }

    /// Each tool row takes the outcome of the result paired with it, and shows its status pill.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_paired_tool_row_takes_the_outcome_of_its_result() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("tools.jsonl",
                [ToolCallLine, ToolResultLine, ToolCallLine.Replace("t1", "t2"), ToolErrorLine.Replace("t1", "t2")]));
            host.Settle();

            await Assert.That(OnlyGroup(host).Calls.Select(i => i.Outcome))
                .IsEquivalentTo([ToolOutcome.Done, ToolOutcome.Error], CollectionOrdering.Matching);
            var pills = ToolRows(host.View)
                .Select(row => row.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("toolStatus") && b.IsVisible))
                .ToList();

            await Assert.That(pills).Count().IsEqualTo(2);
            await host.CloseAsync();
        });
    }

    [Test]
    [Arguments("Read", "/private/tmp/claude-501/a-deliberately-long-worktree-name-for-the-session-bd54/scratchpad/demo.txt", "/", "Read file", 320, 460)]
    [Arguments("Read", @"C:\Users\developer\AppData\Local\Temp\a-deliberately-long-worktree-name-for-the-session-bd54\scratchpad\demo.txt", @"\", "Read file", 320, 460)]
    [Arguments("get_file_context", "/private/tmp/claude-501/a-deliberately-long-worktree-name-for-the-session-bd54/scratchpad/demo.txt", "/", "Read file context", 460, 640)]
    [NotInParallel("AvaloniaSession")]
    public async Task Path_rows_elide_once_and_keep_the_target_when_resized(string name, string path, string separator, string label, int filenameWidth, int parentWidth) {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var encoded = System.Text.Json.Nodes.JsonValue.Create(path).ToJsonString();
                var call = ReadCallLine.Replace("\"Read\"", "\"" + name + "\"")
                    .Replace("\"/repo/x/src/a.cs\"", encoded);
                if (name == "get_file_context") call = call.Replace("file_path", "path");
                await host.LoadAsync(Tmp.CreateFile("paths.jsonl", [call, ReadResultLine]));
                host.View.ColumnSizing.UseLayout(1, double.PositiveInfinity);

                foreach (var width in new[] { 320, 460, 640, 700, 460 }) {
                    host.Window.Width = width + HandleStrips;
                    host.Settle();
                    var detail = host.View.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ToolRowDetail");
                    var rendered = string.Concat(detail.TextLayout.TextLines.Single().TextRuns.Select(run => run.Text.ToString()));

                    await Assert.That(detail.Text).IsEqualTo(path);
                    await Assert.That(rendered.Count(c => c == '…')).IsEqualTo(1);
                    if (width >= filenameWidth)
                        await Assert.That(rendered).EndsWith("demo.txt")
                            .Because($"window width {width}, detail width {detail.Bounds.Width}");
                    if (width >= parentWidth)
                        await Assert.That(rendered).EndsWith("scratchpad" + separator + "demo.txt");
                }

                var toggle = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToolRowToggle");
                await Assert.That(AutomationProperties.GetName(toggle)).IsEqualTo("Show details: " + label + " " + path);
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Patch_rows_keep_the_target_and_additional_file_count_when_resized() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                const string path = "/private/tmp/claude-501/a-deliberately-long-worktree-name-for-the-session-bd54/scratchpad/demo.txt";
                const string patch = $"*** Begin Patch\n*** Update File: {path}\n@@\n-a\n+b\n*** Add File: src/another.cs\n+x\n*** End Patch";
                var input          = new System.Text.Json.Nodes.JsonObject { ["input"] = patch }.ToJsonString();
                var call = ToolCallLine.Replace("\"Bash\"", "\"apply_patch\"").Replace("""{"command":"ls -la"}""", input);
                await host.LoadAsync(Tmp.CreateFile("patch-paths.jsonl", [call, ToolResultLine]));
                host.View.ColumnSizing.UseLayout(1, double.PositiveInfinity);

                foreach (var width in new[] { 460, 640, 700, 460 }) {
                    host.Window.Width = width + HandleStrips;
                    host.Settle();
                    var detail = host.View.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ToolRowDetail");
                    var rendered = string.Concat(detail.TextLayout.TextLines.Single().TextRuns.Select(run => run.Text.ToString()));

                    await Assert.That(rendered.Count(c => c == '…')).IsEqualTo(1);
                    await Assert.That(rendered).EndsWith("demo.txt +1 more");
                    if (width >= 640)
                        await Assert.That(rendered).EndsWith("scratchpad/demo.txt +1 more");
                }
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel("AvaloniaSession")]
    public async Task An_opened_large_tool_output_scrolls_with_pointer_and_keyboard(bool wrapped) {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var output = string.Join(wrapped ? " " : "\n", Enumerable.Repeat("recorded output", 800));
                var encoded = System.Text.Json.Nodes.JsonValue.Create(output).ToJsonString();
                var result = ToolResultLine.Replace("\"ok\"", encoded);
                await host.LoadAsync(Tmp.CreateFile("large-output.jsonl", [ToolCallLine, result, UserLine]));
                var row = ToolRows(host.View).Single();
                var toggle = row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToolRowToggle");
                Click(host, toggle);

                var body = row.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ToolInspection");
                var scroll = body.GetVisualDescendants().OfType<ScrollViewer>().Single();
                await Assert.That(scroll.Extent.Height).IsGreaterThan(scroll.Viewport.Height);
                var chatOffset = host.Scroll.Offset.Y;
                host.Window.MouseWheel(PresentAndLocate(host, scroll), new Vector(0, -1));
                host.Settle();
                await Assert.That(scroll.Offset.Y).IsGreaterThan(0);
                await Assert.That(host.Scroll.Offset.Y).IsEqualTo(chatOffset);

                var pointerOffset = scroll.Offset.Y;
                scroll.Focus();
                host.Press(PhysicalKey.PageDown);
                host.Settle();
                await Assert.That(scroll.Offset.Y).IsGreaterThan(pointerOffset);

                toggle.Focus();
                host.Press(PhysicalKey.Enter);
                host.Settle();
                await Assert.That(body.IsEffectivelyVisible).IsFalse();
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Wheeling_over_tool_output_scrolls_the_output_and_never_the_chat_even_at_its_end() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var output = string.Join("\n", Enumerable.Repeat("recorded output", 800));
                var encoded = System.Text.Json.Nodes.JsonValue.Create(output).ToJsonString();
                var result = ToolResultLine.Replace("\"ok\"", encoded);
                await host.LoadAsync(Tmp.CreateFile("wheel-output.jsonl",
                    [.. Enumerable.Repeat(UserLine, 4), ToolCallLine, result, .. Enumerable.Repeat(UserLine, 30)]));
                WheelUp(host);
                host.Settle();
                var row = ToolRows(host.View).Single();
                Click(host, row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToolRowToggle"));
                var inner = row.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ToolInspection")
                    .GetVisualDescendants().OfType<ScrollViewer>().Single();
                inner.BringIntoView();
                var over = PresentAndLocate(host, inner);
                var chatOffset = host.Scroll.Offset.Y;

                host.Window.MouseWheel(over, new Vector(0, -100_000));
                host.Settle();
                await Assert.That(inner.Offset.Y).IsGreaterThan(0);
                await Assert.That(host.Scroll.Offset.Y).IsEqualTo(chatOffset);

                host.Window.MouseWheel(over, new Vector(0, -3));
                host.Settle();
                await Assert.That(host.Scroll.Offset.Y).IsEqualTo(chatOffset);
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Returning_from_tool_details_by_keyboard_reveals_the_collapse_toggle_without_following_new_messages() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var output = string.Join("\n", Enumerable.Repeat("recorded output", 800));
                var encoded = System.Text.Json.Nodes.JsonValue.Create(output).ToJsonString();
                var result = ToolResultLine.Replace("\"ok\"", encoded);
                var path = Tmp.CreateFile("return-from-output.jsonl",
                    [.. Enumerable.Repeat(UserLine, 4), ToolCallLine, result, .. Enumerable.Repeat(UserLine, 30)]);
                await host.LoadAsync(path);
                WheelUp(host);
                host.Settle();
                var row = ToolRows(host.View).Single();
                var toggle = row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToolRowToggle");
                Click(host, toggle);
                var body = row.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ToolInspection");
                var inner = body.GetVisualDescendants().OfType<ScrollViewer>().Single();
                toggle.Focus(NavigationMethod.Tab);
                host.Press(PhysicalKey.PageDown);
                host.Settle();
                var hiddenTop = toggle.TranslatePoint(default, host.Scroll)!.Value.Y;
                await Assert.That(hiddenTop + toggle.Bounds.Height).IsLessThan(0);
                var pagedOffset = host.Scroll.Offset.Y;

                inner.Focus(NavigationMethod.Pointer);
                toggle.Focus(NavigationMethod.Pointer);
                host.Settle();
                await Assert.That(host.Scroll.Offset.Y).IsEqualTo(pagedOffset);

                inner.Focus(NavigationMethod.Tab);
                host.Press(PhysicalKey.PageDown);
                host.Settle();
                var outputOffset = inner.Offset.Y;
                await Assert.That(outputOffset).IsGreaterThan(0);
                await Assert.That(host.Scroll.Offset.Y).IsEqualTo(pagedOffset);
                host.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Shift);
                host.Settle();

                await Assert.That(toggle.IsFocused).IsTrue();
                var visibleTop = toggle.TranslatePoint(default, host.Scroll)!.Value.Y;
                await Assert.That(visibleTop).IsGreaterThanOrEqualTo(0);
                await Assert.That(visibleTop + toggle.Bounds.Height).IsLessThanOrEqualTo(host.Scroll.Viewport.Height);
                await Assert.That(inner.Offset.Y).IsEqualTo(outputOffset);
                var focusedOffset = host.Scroll.Offset.Y;
                await host.AppendAndTickAsync(path, 5);
                host.Settle();
                await Assert.That(host.Scroll.Offset.Y).IsEqualTo(focusedOffset);
                await Assert.That(host.AtBottom()).IsFalse();
                host.Press(PhysicalKey.Enter);
                host.Settle();
                await Assert.That(body.IsEffectivelyVisible).IsFalse();
            } finally { await host.CloseAsync(); }
        });
    }

    /// A click on a tool row opens what its call recorded — status, command and output, each
    /// selectable — and a second click closes it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Clicking_a_tool_row_opens_its_recorded_command_and_output() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("open.jsonl", [ToolCallLine, ToolErrorLine]));
            host.Settle();
            var row = ToolRows(host.View).Single();
            var toggle = row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToolRowToggle");
            var body = row.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ToolInspection");
            await Assert.That(body.IsEffectivelyVisible).IsFalse();
            await Assert.That(AutomationProperties.GetName(toggle)).IsEqualTo("Show details: Ran command ls -la");

            Click(host, toggle);

            await Assert.That(OnlyGroup(host).Calls[0].IsExpanded).IsTrue();
            await Assert.That(body.IsEffectivelyVisible).IsTrue();
            var texts = body.GetVisualDescendants().OfType<SelectableTextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToList();
            await Assert.That(texts).IsEquivalentTo(new[] { "Failed", "ls -la", "boom" }, CollectionOrdering.Matching);
            await Assert.That(AutomationProperties.GetName(toggle)).IsEqualTo("Hide details: Ran command ls -la");

            Click(host, toggle);
            await Assert.That(body.IsEffectivelyVisible).IsFalse();
            await host.CloseAsync();
        });
    }

    /// Pins that Enter reaches the send: the composer consumes it, the typed text leaves as one
    /// bracketed paste followed by the CR, and no newline is left behind in the box.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Enter_sends_the_typed_text_and_leaves_no_newline_behind() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var client = await host.AttachAsync(Tmp.CreateFile("send.jsonl", UserLine));
            host.Type("hi");
            await Assert.That(host.Composer.Text).IsEqualTo("hi");

            host.PressEnter(RawInputModifiers.None);

            await Assert.That(host.Composer.Text ?? "").IsEqualTo("");
            await Assert.That(host.Chat.ComposerText).IsEqualTo("");
            await WaitUntilAsync(() => client.SentInput.Count == 1, what: "paste written");
            await Assert.That(client.SentInput[0]).IsEquivalentTo(TerminalInputEncoder.Paste("hi"));

            host.Time.Advance(CrDelay);
            await host.Terminal.PendingDeliveryForTesting!;
            await Assert.That(client.SentInput.Select(Encoding.UTF8.GetString))
                .IsEquivalentTo(["\e[200~hi\e[201~", "\r"], CollectionOrdering.Matching);
            await host.CloseAsync();
        });
    }

    /// Enter on an open command picker inserts the highlighted command and sends nothing: the view's own send
    /// handler on the composer must not see the key first, or the half-typed query goes out and the agent's
    /// own completion runs a command the queued row never matches.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Enter_on_an_open_command_picker_inserts_the_command_instead_of_sending_the_query() {
        await RunOnUiAsync(async () => {
            var picker = new ComposerPicker(
                Observable.Return<ComposerContext?>(new("/repo", HarnessId.Claude)),
                new CommandCompletion(_ => Task.FromResult<IReadOnlyList<HostedAgentCommand>>([new("simplify", null, null), new("insights", null, null)]), _ => '/'),
                new MentionCompletion(_ => Task.FromResult<IReadOnlyList<string>>([]), (_, _) => Task.FromResult<IReadOnlyList<string>>([])));
            var host = new Host(picker: picker);
            var client = await host.AttachAsync(Tmp.CreateFile("pick.jsonl", UserLine));
            host.Type("/si");
            host.Settle();
            await Assert.That(picker.Rows.Count).IsEqualTo(2);

            host.PressEnter(RawInputModifiers.None);
            host.Settle();

            await Assert.That(host.Composer.Text).IsEqualTo("/simplify ");
            await Assert.That(client.SentInput).IsEmpty();

            host.PressEnter(RawInputModifiers.None);
            await WaitUntilAsync(() => client.SentInput.Count == 1, what: "paste written");
            await Assert.That(client.SentInput[0]).IsEquivalentTo(TerminalInputEncoder.Paste("/simplify "));
            await host.CloseAsync();
        });
    }

    /// A request drafted from elsewhere, such as a sidebar menu, follows what the user typed and takes
    /// the focus with the caret at its end, so Enter sends it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_drafted_request_takes_the_focus_so_Enter_sends_it() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var client = await host.AttachAsync(Tmp.CreateFile("draft.jsonl", UserLine));
            host.Type("note");
            host.View.GetVisualDescendants().OfType<Button>().First(b => b is { Focusable: true, IsEffectivelyVisible: true }).Focus();
            host.Settle();

            host.Chat.Draft("File it");
            host.Settle();
            await Assert.That(host.Composer.IsFocused).IsTrue();
            await Assert.That(host.Composer.CaretIndex).IsEqualTo("note\n\nFile it".Length);

            host.PressEnter(RawInputModifiers.None);
            await WaitUntilAsync(() => client.SentInput.Count == 1, what: "paste written");
            await Assert.That(client.SentInput[0]).IsEquivalentTo(TerminalInputEncoder.Paste("note\n\nFile it"));
            await host.CloseAsync();
        });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel("AvaloniaSession")]
    public async Task Interrupt_from_the_button_or_composer_preserves_the_draft_and_staged_files(bool button) {
        await RunOnUiAsync(async () => {
            var host = new Host(show: false);
            host.Window.Width = 550;
            host.Show();
            try {
                var path = Tmp.CreateFile("escape.jsonl", [UserLine]);
                var client = await host.AttachAsync(path);
                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                    TranscriptPath = path, Status = "Running", AwaitingInput = false, TurnAttested = true,
                });
                host.Type("keep this draft");
                host.Chat.Tray.AddAll([new StagedAttachment("notes.txt", "text/plain", new byte[] { 1 })]);
                if (button) Click(host, host.View.FindControl<Button>("InterruptButton")!);
                else host.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                host.Settle();
                await Assert.That(client.SentInput).Count().IsEqualTo(1);
                await Assert.That(client.SentInput[0]).IsEquivalentTo(new byte[] { 0x1b });
                await Assert.That(host.Composer.Text).IsEqualTo("keep this draft");
                await Assert.That(host.Chat.Tray.Items.Select(f => f.FileName)).IsEquivalentTo(["notes.txt"]);
                await Assert.That(host.Chat.ShowsComposer).IsTrue();
            } finally { await host.CloseAsync(); }
        });
    }

    /// A Working status is not proof of a turn: an idle PTY prompt reports AwaitingInput false
    /// until a Stop lands. The button stays, so the shortcut's own gate is what keeps Escape off it.
    [Test]
    [Arguments(null)]
    [Arguments(false)]
    [NotInParallel("AvaloniaSession")]
    public async Task Escape_does_not_reach_a_prompt_without_a_confirmed_foreground_turn(bool? turnAttested) {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var path = Tmp.CreateFile("escape-idle.jsonl", [UserLine]);
                var client = await host.AttachAsync(path);
                var ancestorSawEscape = false;
                host.Window.KeyDown += (_, e) => ancestorSawEscape |= e.Key == Key.Escape;
                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                    TranscriptPath = path, Status = "Running", AwaitingInput = false, TurnAttested = turnAttested,
                });
                host.Settle();
                await Assert.That(host.Chat.ShowsInterrupt).IsTrue();
                await Assert.That(host.Chat.CanInterruptWithEscape).IsFalse();
                await Assert.That(host.View.FindControl<Button>("InterruptButton")!.Content).IsEqualTo("Interrupt");
                host.Type("keep this draft");
                host.Press(PhysicalKey.Escape);
                await Assert.That(client.SentInput).IsEmpty();
                await Assert.That(ancestorSawEscape).IsFalse();
                await Assert.That(host.Composer.Text).IsEqualTo("keep this draft");
                // An attested turn may be interrupted; the same shortcut goes inert as soon as it ends.
                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                    TranscriptPath = path, Status = "Running", AwaitingInput = false, TurnAttested = true,
                });
                host.Settle();
                await Assert.That(host.View.FindControl<Button>("InterruptButton")!.Content).IsEqualTo("Interrupt (Esc)");
                host.Press(PhysicalKey.Escape);
                await Assert.That(client.SentInput).Count().IsEqualTo(1);
                await Assert.That(client.SentInput[0]).IsEquivalentTo(new byte[] { 0x1b });
                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                    TranscriptPath = path, Status = "Running", AwaitingInput = true, TurnAttested = false,
                });
                host.Settle();
                host.Press(PhysicalKey.Escape);
                await Assert.That(client.SentInput).Count().IsEqualTo(1);
                await Assert.That(host.Terminal.State.Phase).IsEqualTo(TerminalSessionPhase.Attached);
                await Assert.That(host.Composer.Text).IsEqualTo("keep this draft");
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_child_control_can_consume_Escape_before_the_chat_interrupts() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var path = Tmp.CreateFile("escape-child.jsonl", [UserLine]);
                var client = await host.AttachAsync(path);
                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                    TranscriptPath = path, Status = "Running", AwaitingInput = false, TurnAttested = true,
                });
                host.Settle();
                await Assert.That(host.Chat.CanInterruptWithEscape).IsTrue();
                host.Type("keep this draft");
                var consumed = false;
                host.Composer.KeyDown += (_, e) => {
                    if (e.Key != Key.Escape) return;
                    consumed = true;
                    e.Handled = true;
                };
                host.Press(PhysicalKey.Escape);
                await Assert.That(consumed).IsTrue();
                await Assert.That(client.SentInput).IsEmpty();
                await Assert.That(host.Composer.Text).IsEqualTo("keep this draft");
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Escape_dismisses_the_composer_context_menu_before_interrupting_the_turn() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var path = Tmp.CreateFile("escape-menu.jsonl", [UserLine]);
                var client = await host.AttachAsync(path);
                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                    TranscriptPath = path, Status = "Running", AwaitingInput = false, TurnAttested = true,
                });
                host.Settle();
                await Assert.That(host.Chat.CanInterruptWithEscape).IsTrue();
                host.Type("keep this draft");
                var item = new MenuItem { Header = "Copy" };
                var menu = new ContextMenu { ItemsSource = new[] { item } };
                host.Composer.ContextMenu = menu;
                menu.Open(host.Composer);
                host.Settle();
                item.Focus();
                await Assert.That(menu.IsOpen).IsTrue();
                host.Press(PhysicalKey.Escape);
                await Assert.That(menu.IsOpen).IsFalse();
                await Assert.That(client.SentInput).IsEmpty();
                host.Composer.Focus();
                host.Press(PhysicalKey.Escape);
                await Assert.That(client.SentInput).Count().IsEqualTo(1);
                await Assert.That(client.SentInput[0]).IsEquivalentTo(new byte[] { 0x1b });
                await Assert.That(host.Composer.Text).IsEqualTo("keep this draft");
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_queue_banner_shows_sent_text_until_the_transcript_echoes_it() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("queue.jsonl", [UserLine]);
            var client = await host.AttachAsync(path);
            host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with { TranscriptPath = path, Status = "Running", AwaitingInput = false });
            host.Type("queued follow-up");
            host.PressEnter(RawInputModifiers.None);
            host.Settle();
            var banner = host.View.FindControl<Border>("QueuedMessagesBanner")!;
            await Assert.That(banner.IsVisible).IsTrue();
            await Assert.That(banner.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "queued follow-up")).IsTrue();
            await Assert.That(banner.GetVisualDescendants().OfType<TextBlock>().Any(t => t is { Text: "Delivery unconfirmed", IsVisible: true })).IsFalse();
            await Assert.That(banner.GetVisualDescendants().OfType<TextBlock>().Any(t => t is { Text: QueuedChatMessage.AwaitingPickupNote, IsVisible: true })).IsTrue();
            // The paste is still in flight, so Send appears once the channel will take text.
            host.Time.Advance(CrDelay);
            await host.Terminal.PendingDeliveryForTesting!;
            host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with { TranscriptPath = path, Status = "Running", AwaitingInput = true });
            host.Settle();
            await Assert.That(banner.GetVisualDescendants().OfType<TextBlock>().Any(t => t is { Text: QueuedChatMessage.IdlePickupNote, IsVisible: true })).IsTrue();
            await Assert.That(banner.GetVisualDescendants().OfType<TextBlock>().Any(t => t is { Text: QueuedChatMessage.AwaitingPickupNote, IsVisible: true })).IsFalse();
            var send = banner.GetVisualDescendants().OfType<Button>().Single(b => b is { Name: "SendQueuedButton", IsVisible: true });
            await Assert.That(send.Content).IsEqualTo("Send again");
            host.Type("queued follow-up");
            Click(host, send);
            await WaitUntilAsync(() => client.SentInput.Count == 3, what: "queued text pasted a second time");
            await Assert.That(client.SentInput[2]).IsEquivalentTo(TerminalInputEncoder.Paste("queued follow-up"));
            await Assert.That(host.Chat.QueuedMessages).IsEmpty();
            await Assert.That(host.Composer.Text).IsEqualTo("queued follow-up");
            host.Time.Advance(CrDelay);
            await host.Terminal.PendingDeliveryForTesting!;
            await Assert.That(client.SentInput[3]).IsEquivalentTo(new byte[] { 13 });
            host.Settle();
            await Assert.That(banner.IsVisible).IsFalse().Because("an idle agent takes the retry at once, so it shows as the user's turn");
            await Assert.That(host.Chat.Items.OfType<UserTurnItem>().Any(t => t is { IsSending: true, Text: "queued follow-up" })).IsTrue();
            host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with { TranscriptPath = path, Status = "Completed" });
            host.Settle();
            await Assert.That(host.Chat.Items.OfType<UserTurnItem>().Any(t => t.IsSending)).IsFalse();
            await Assert.That(banner.GetVisualDescendants().OfType<TextBlock>().Any(t => t is { Text: "Delivery unconfirmed", IsVisible: true })).IsTrue();
            await Assert.That(banner.GetVisualDescendants().OfType<TextBlock>().Any(t => t is { Text: QueuedChatMessage.AwaitingPickupNote, IsVisible: true })).IsFalse();
            await host.AppendLinesAndTickAsync(path, UserLine.Replace("hello", "queued follow-up"));
            await Assert.That(banner.IsVisible).IsFalse();
            await Assert.That(host.Composer.Text).IsEqualTo("queued follow-up");
            await host.CloseAsync();
        });
    }

    /// Pins the arrow keys' contract: ↑ recalls only from the start of the top line and leaves the
    /// caret there, ↓ steps newer only from the end of the last line and leaves it there, each key
    /// first takes the caret to that edge, lines in between stay the TextBox's own moves, and ↓
    /// past the newest restores the draft.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Up_recalls_sent_prompts_and_down_returns_to_the_empty_draft() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.AttachAsync(Tmp.CreateFile("recall.jsonl", UserLine));
            await host.SendAsync("first");
            await host.SendAsync("top", "bottom");
            var multi = "top" + Environment.NewLine + "bottom";
            await Assert.That(host.Composer.Text ?? "").IsEqualTo("");

            host.Press(PhysicalKey.ArrowUp);
            await Assert.That(host.Composer.Text).IsEqualTo(multi);
            await Assert.That(host.Composer.CaretIndex).IsEqualTo(0);

            host.Press(PhysicalKey.ArrowDown);
            await Assert.That(host.Composer.Text).IsEqualTo(multi);
            await Assert.That(host.Composer.CaretIndex).IsGreaterThan(3);
            host.Press(PhysicalKey.ArrowDown);
            await Assert.That(host.Composer.CaretIndex).IsEqualTo(multi.Length);

            host.Press(PhysicalKey.ArrowUp);
            await Assert.That(host.Composer.Text).IsEqualTo(multi);
            await Assert.That(host.Composer.CaretIndex).IsEqualTo(3);
            host.Press(PhysicalKey.ArrowUp);
            await Assert.That(host.Composer.Text).IsEqualTo(multi);
            await Assert.That(host.Composer.CaretIndex).IsEqualTo(0);

            host.Press(PhysicalKey.ArrowUp);
            await Assert.That(host.Composer.Text).IsEqualTo("first");
            await Assert.That(host.Composer.CaretIndex).IsEqualTo(0);
            host.Press(PhysicalKey.ArrowUp);
            await Assert.That(host.Composer.Text).IsEqualTo("first");

            host.Press(PhysicalKey.ArrowDown);
            await Assert.That(host.Composer.Text).IsEqualTo("first");
            await Assert.That(host.Composer.CaretIndex).IsEqualTo("first".Length);
            host.Press(PhysicalKey.ArrowDown);
            await Assert.That(host.Composer.Text).IsEqualTo(multi);
            await Assert.That(host.Composer.CaretIndex).IsEqualTo(multi.Length);
            host.Press(PhysicalKey.ArrowDown);
            await Assert.That(host.Composer.Text ?? "").IsEqualTo("");
            await host.CloseAsync();
        });
    }

    /// A typed draft takes ↑ to its start, then gives way to the newest prompt, and comes back
    /// once ↓ steps past it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Up_over_a_typed_draft_recalls_and_down_restores_the_draft() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.AttachAsync(Tmp.CreateFile("recall-draft.jsonl", UserLine));
            await host.SendAsync("first");
            host.Type("typing");

            host.Press(PhysicalKey.ArrowUp);
            await Assert.That(host.Composer.Text).IsEqualTo("typing");
            await Assert.That(host.Composer.CaretIndex).IsEqualTo(0);
            host.Press(PhysicalKey.ArrowUp);
            await Assert.That(host.Composer.Text).IsEqualTo("first");

            host.Press(PhysicalKey.ArrowDown);
            host.Press(PhysicalKey.ArrowDown);
            await Assert.That(host.Composer.Text).IsEqualTo("typing");
            await Assert.That(host.Composer.CaretIndex).IsEqualTo("typing".Length);
            await host.CloseAsync();
        });
    }

    /// A selection makes ↑/↓ the TextBox's own collapse-and-move, so a recall must not replace
    /// the text underneath it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Arrow_keys_over_a_selection_leave_the_recalled_text_alone() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.AttachAsync(Tmp.CreateFile("recall-selection.jsonl", UserLine));
            await host.SendAsync("first");
            await host.SendAsync("second");

            host.Press(PhysicalKey.ArrowUp);
            await Assert.That(host.Composer.Text).IsEqualTo("second");
            host.Composer.SelectionStart = 0;
            host.Composer.SelectionEnd = 3;
            host.Press(PhysicalKey.ArrowUp);
            await Assert.That(host.Composer.Text).IsEqualTo("second");

            host.Composer.SelectionStart = 6;
            host.Composer.SelectionEnd = 2;
            host.Press(PhysicalKey.ArrowDown);
            await Assert.That(host.Composer.Text).IsEqualTo("second");
            await host.CloseAsync();
        });
    }

    /// The composer wraps, so a long prompt with no newline still has rows below and above the
    /// caret: ↓ from the top row and ↑ from the bottom one stay the TextBox's own row moves.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Up_climbs_the_wrapped_rows_of_a_recall_before_stepping_older() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.AttachAsync(Tmp.CreateFile("recall-wrap.jsonl", UserLine));
            await host.SendAsync("first");
            var wrapped = string.Join(' ', Enumerable.Repeat("wrapped", 60));
            await host.SendAsync(wrapped);

            host.Press(PhysicalKey.ArrowUp);
            await Assert.That(host.Composer.Text).IsEqualTo(wrapped);
            await Assert.That(host.Composer.GetLineCount()).IsGreaterThan(1);

            host.Press(PhysicalKey.ArrowDown);
            await Assert.That(host.Composer.Text).IsEqualTo(wrapped);
            await Assert.That(host.Composer.CaretIndex).IsGreaterThan(0);
            await Assert.That(host.Composer.CaretIndex).IsLessThan(wrapped.Length);

            host.Composer.CaretIndex = wrapped.Length;
            var presses = 0;
            while (host.Composer.Text == wrapped && presses < 20) {
                host.Press(PhysicalKey.ArrowUp);
                presses++;
            }
            await Assert.That(host.Composer.Text).IsEqualTo("first");
            await Assert.That(presses).IsGreaterThan(2);
            await host.CloseAsync();
        });
    }

    /// While an input method shows preedit text the arrows pick its candidates, so neither moves
    /// the caret to an edge nor recalls.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Arrow_keys_during_an_input_method_composition_recall_nothing() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.AttachAsync(Tmp.CreateFile("recall-ime.jsonl", UserLine));
            await host.SendAsync("first");
            host.Type("typing");
            var presenter = host.Composer.GetVisualDescendants().OfType<TextPresenter>().First();

            presenter.PreeditText = "ni";
            host.Press(PhysicalKey.ArrowUp);
            host.Press(PhysicalKey.ArrowUp);
            await Assert.That(host.Composer.Text).IsEqualTo("typing");
            await Assert.That(host.Composer.CaretIndex).IsEqualTo("typing".Length);

            presenter.PreeditText = null;
            host.Press(PhysicalKey.ArrowUp);
            host.Press(PhysicalKey.ArrowUp);
            await Assert.That(host.Composer.Text).IsEqualTo("first");
            await host.CloseAsync();
        });
    }

    /// Pins the other half of the key contract: Shift+Enter stays the TextBox's own newline and
    /// sends nothing.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Shift_enter_inserts_a_newline_and_sends_nothing() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var client = await host.AttachAsync(Tmp.CreateFile("newline.jsonl", UserLine));
            host.Type("hi");

            host.PressEnter(RawInputModifiers.Shift);

            await Assert.That(host.Composer.Text).IsEqualTo("hi" + Environment.NewLine);
            await Assert.That(client.SentInput).IsEmpty();
            await host.CloseAsync();
        });
    }

    /// Pins that a refused send still consumes Enter: nothing goes out and the text survives
    /// intact, so the user can send it again once the hint's reason clears.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Enter_on_a_refused_send_neither_sends_nor_inserts_a_newline() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            host.Type("hi");
            await Assert.That(host.Terminal.CanAcceptText).IsFalse();

            host.PressEnter(RawInputModifiers.None);

            await Assert.That(host.Composer.Text).IsEqualTo("hi");
            await Assert.That(host.Chat.ComposerText).IsEqualTo("hi");
            await Assert.That(host.Attach.Created).IsEmpty();
            await host.CloseAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_user_turn_renders_as_markdown() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("user.jsonl",
                ["""{"type":"user","message":{"role":"user","content":"say **hi** there"}}"""]));
            host.Settle();
            var view = host.View.GetVisualDescendants().OfType<MarkdownView>().Single();
            var paragraph = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("markdown-paragraph"));
            await Assert.That(paragraph.Inlines!.OfType<Bold>().Count()).IsEqualTo(1);
            await Assert.That(paragraph.Inlines!.Text).IsEqualTo("say hi there");
            await host.CloseAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_bang_command_renders_as_a_command_card() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("bash.jsonl", [
                """{"type":"user","message":{"content":"<bash-input>kubectl get pods</bash-input>"}}""",
                """{"type":"user","message":{"content":"<bash-stdout>NAME\nweb</bash-stdout><bash-stderr>warn</bash-stderr>"}}""",
            ]));
            host.Settle();
            var command = host.View.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("shellCommand"));
            await Assert.That(command.HorizontalAlignment).IsEqualTo(Avalonia.Layout.HorizontalAlignment.Right);
            var chip = command.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("toolKindChip"));
            await Assert.That(chip.Text).IsEqualTo("You");
            var commandLine = command.GetVisualDescendants().OfType<SelectableTextBlock>().Single();
            await Assert.That(commandLine.Text).IsEqualTo("! kubectl get pods");
            await Assert.That(commandLine.Classes).Contains("toolLine");
            var output = host.View.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("shellOutput"));
            await Assert.That(output.HorizontalAlignment).IsEqualTo(Avalonia.Layout.HorizontalAlignment.Left);
            var outputChip = output.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("toolKindChip"));
            await Assert.That(outputChip.Text).IsEqualTo("Output");
            var outputLine = output.GetVisualDescendants().OfType<SelectableTextBlock>().Single();
            await Assert.That(outputLine.Text).IsEqualTo("NAME\nweb\nwarn");
            await Assert.That(outputLine.Classes).Contains("prose");
            await Assert.That(command.GetVisualDescendants().OfType<MarkdownView>().Any()).IsFalse();
            await Assert.That(output.GetVisualDescendants().OfType<MarkdownView>().Any()).IsFalse();
            await host.CloseAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task System_notes_carry_a_kind_chip_and_message_authors_stay_hidden() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("chips.jsonl", [
                """{"type":"user","timestamp":"2026-11-02T09:04:00Z","message":{"role":"user","content":"hello"}}""",
                """{"type":"assistant","timestamp":"2026-11-02T09:05:00Z","message":{"content":[{"type":"text","text":"hi"}]}}""",
                """{"type":"user","origin":{"kind":"task-notification"},"message":{"content":"<task-notification>\n<summary>Agent finished</summary>\n<result>\nAll good.\n</result>\n</task-notification>"}}""",
            ]));
            host.Settle();
            var chips = host.View.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.Classes.Contains("toolKindChip") && t.IsEffectivelyVisible)
                .Select(t => t.Text ?? "")
                .ToList();
            await Assert.That(chips).IsEquivalentTo(["Background task · Agent finished"]);
            await host.CloseAsync();
        });
    }

    /// Each message between the person and the agent offers a copy of itself, hidden until the
    /// pointer is over that message; tool rows offer none.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task User_and_assistant_messages_reveal_a_copy_button_on_hover() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("copy.jsonl", [
                """{"type":"user","message":{"role":"user","content":"hello"}}""",
                """{"type":"assistant","message":{"content":[{"type":"text","text":"hi **there**"}]}}""",
                ToolCallLine, ToolResultLine,
            ]));
            host.Settle();
            var copies = host.View.GetVisualDescendants().OfType<MessageCopyButton>().Where(c => c.IsEffectivelyVisible).ToList();
            await Assert.That(copies.Select(c => (c.Text ?? "", c.Flavor))).IsEquivalentTo([
                ("hello", MarkdownFlavor.Prompt),
                ("hi **there**", MarkdownFlavor.Chat),
            ], CollectionOrdering.Matching);
            await Assert.That(copies.All(c => c.Opacity == 0)).IsTrue();

            var assistant = copies[1];
            // The reply ends at its tool call, so its Copy sits after that card, and the message above reveals it.
            await Assert.That(assistant.FindAncestorOfType<ChatRowContainer>()!.DataContext).IsTypeOf<ToolGroupItem>();
            var row = host.View.GetVisualDescendants().OfType<ChatMessageRow>().Single(r => r.DataContext is AssistantTextItem);
            host.Window.MouseMove(row.TranslatePoint(new Point(4, 4), host.Window)!.Value);
            host.Settle();
            await Assert.That(assistant.Opacity).IsEqualTo(1);
            await Assert.That(copies[0].Opacity).IsEqualTo(0);
            await host.CloseAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Message_chrome_keeps_mixed_rows_still_and_leaves_prose_selectable() =>
        RunOnUiAsync(async () => {
            var reading = new DesktopReadingResources(Application.Current!);
            var palette = new DesktopPalette(Application.Current!);
            var host = new Host(show: false, marks: false);
            host.Window.Content = null;
            host.Window.Content = new LayoutTransformControl { Child = host.View, LayoutTransform = new ScaleTransform(1.3, 1.3) };
            host.Window.Height = 900;
            host.Show();
            try {
                const string tiny = """{"type":"user","timestamp":"2026-11-02T09:04:00Z","message":{"role":"user","content":"ok"}}""";
                const string reply = """{"type":"assistant","timestamp":"2026-11-02T09:05:00Z","message":{"content":[{"type":"text","text":"Open [docs](https://example.com/docs) and run `resume`."}]}}""";
                const string note = """{"type":"user","origin":{"kind":"task-notification"},"message":{"content":"<task-notification>\n<summary>Agent finished</summary>\n<result>\nAll good.\n</result>\n</task-notification>"}}""";
                var path = Tmp.CreateFile("mixed-chrome.jsonl", [tiny, reply, note, reply, ToolCallLine, ToolResultLine, reply]);
                await host.LoadAsync(path);
                var list = host.View.FindControl<ItemsControl>("ChatItems")!;
                var user = host.View.GetVisualDescendants().OfType<ChatMessageRow>().First();
                await Assert.That(MessageAuthor(user)!.IsEffectivelyVisible).IsFalse();
                await Assert.That(MessageTime(user).Opacity).IsEqualTo(0);

                palette.TryApply(DesktopTheme.Light);
                reading.Apply(new DesktopAppearancePreferences());
                host.Settle();
                await Assert.That(MessageTime(user).Opacity).IsEqualTo(0);

                palette.TryApply(DesktopTheme.Dark);
                host.Window.Width = 460;
                reading.Apply(new DesktopAppearancePreferences(DesktopDensity.Compact));
                host.Settle();

                (int Index, Rect Bounds)[] Positions() => list.GetRealizedContainers()
                    .Select(container => (list.IndexFromContainer(container), container.Bounds)).OrderBy(x => x.Item1).ToArray();
                var initial = Positions();
                await Assert.That(initial.Length).IsGreaterThanOrEqualTo(6);
                await Assert.That(host.Chat.Items[2]).IsTypeOf<SystemNoteItem>();
                await Assert.That(host.Chat.Items[4]).IsTypeOf<ToolGroupItem>();

                host.Window.MouseMove(new Point(4, 4));
                host.Settle();
                var messageRows = host.View.GetVisualDescendants().OfType<ChatMessageRow>().ToArray();
                // Neither the background task's note nor the tool call splits the agent's reply to the prompt.
                var chatItems = host.Chat.Items;
                await Assert.That(chatItems.Where(static item => item.EndsReply)).IsEquivalentTo(new[] { chatItems[^1] }, CollectionOrdering.Matching);
                foreach (var row in messageRows) {
                    var prose = row.GetVisualDescendants().OfType<MarkdownView>().Single();
                    var time = MessageTime(row);
                    var copy = Copy(row)!;
                    var button = copy.FindControl<Button>("CopyButton")!;
                    await Assert.That(MessageAuthor(row)?.IsEffectivelyVisible ?? false).IsFalse();
                    await Assert.That(time.Opacity).IsEqualTo(0);
                    await Assert.That(copy.Opacity).IsEqualTo(0);
                    host.Window.MouseMove(PresentAndLocate(host, prose));
                    host.Settle();
                    await Assert.That(time.Opacity).IsEqualTo(1);
                    await Assert.That(copy.Opacity).IsEqualTo(1);
                    var proseBottom = prose.TranslatePoint(new Point(0, prose.Bounds.Height), row)!.Value.Y;
                    await Assert.That(time.TranslatePoint(default, row)!.Value.Y).IsGreaterThanOrEqualTo(proseBottom);
                    await Assert.That(button.TranslatePoint(default, row)!.Value.Y).IsGreaterThanOrEqualTo(proseBottom);
                    host.Window.MouseMove(PresentAndLocate(host, button));
                    host.Settle();
                    await Assert.That(time.Opacity).IsEqualTo(1);
                    await Assert.That(copy.Opacity).IsEqualTo(1);
                    await Assert.That(Positions()).IsEquivalentTo(initial, CollectionOrdering.Matching);
                    host.Window.MouseMove(new Point(4, 4));
                    host.Settle();
                }
                var replyCopy = Copy(messageRows[^1])!;
                host.Window.MouseMove(PresentAndLocate(host, messageRows[^1].GetVisualDescendants().OfType<MarkdownView>().Single()));
                Click(host, replyCopy.FindControl<Button>("CopyButton")!);
                await replyCopy.PendingCopyForTesting!;
                const string replyText = "Open [docs](https://example.com/docs) and run `resume`.";
                await Assert.That(await host.Window.Clipboard!.TryGetTextAsync()).IsEqualTo($"{replyText}\n\n{replyText}\n\n{replyText}");
                // The context menu's Copy message copies the message it opened on, not the reply that message ends.
                var inner = messageRows[^1].GetVisualDescendants().OfType<MarkdownView>().Single();
                var innerParagraph = inner.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("markdown-paragraph"));
                Invoke(MenuRow(OpenContextMenu(host, inner, innerParagraph), "Copy message"));
                for (var tries = 0; tries < 50 && await host.Window.Clipboard!.TryGetTextAsync() != replyText; tries++) {
                    await Task.Delay(10);
                    host.Settle();
                }
                await Assert.That(await host.Window.Clipboard!.TryGetTextAsync()).IsEqualTo(replyText);
                host.Window.MouseMove(new Point(4, 4));
                host.Settle();

                var blank = user.TranslatePoint(new Point(2, user.Bounds.Height / 2), host.Window)!.Value;
                host.Window.MouseMove(blank);
                host.Settle();
                await Assert.That(MessageTime(user).Opacity).IsEqualTo(0);

                var prompt = user.GetVisualDescendants().OfType<MarkdownView>().Single();
                var tinyProse = MarkdownViewHarness.Paragraphs(prompt).Single();
                var firstGlyph = tinyProse.TextLayout.HitTestTextPosition(0);
                var afterLastGlyph = tinyProse.TextLayout.HitTestTextPosition(2);
                var begin = tinyProse.TranslatePoint(new Point(-4, firstGlyph.Height / 2), host.Window)!.Value;
                var end = tinyProse.TranslatePoint(new Point(afterLastGlyph.X + 1, afterLastGlyph.Height / 2), host.Window)!.Value;
                host.Window.MouseMove(begin);
                host.Window.MouseDown(begin, MouseButton.Left);
                host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                host.Window.MouseUp(end, MouseButton.Left);
                host.Settle();
                await prompt.CopySelectionAsync();
                await Assert.That(await host.Window.Clipboard!.TryGetTextAsync()).IsEqualTo("ok");

                await host.AppendLinesAndTickAsync(path, tiny, tiny, reply);
                await Assert.That(host.Chat.Items[^3]).IsTypeOf<UserTurnItem>();
                await Assert.That(host.Chat.Items[^2]).IsTypeOf<UserTurnItem>();
                await Assert.That(host.Chat.Items[^1]).IsTypeOf<AssistantTextItem>();
                var items = (Avalonia.Collections.AvaloniaList<ChatItemViewModel>)host.Chat.Items;
                prompt.ClearSelection();
                const string lead = "I finished the follow-up and inspected each of the restored checkpoints to make sure the retry completed. Open ";
                const string detail = lead + "[the code](https://example.com/code) for the `resume` entry point.";
                var longReply = new AssistantTextItem(detail, ((AssistantTextItem)items[^1]).Time);
                items.Add(longReply);
                host.Settle();
                host.Scroll.ScrollToEnd();
                host.Settle();
                await Assert.That(items[^2]).IsTypeOf<AssistantTextItem>();
                await Assert.That(((AssistantTextItem)items[^2]).EndsReply).IsFalse();
                await Assert.That(longReply.Reply!.Text).IsEqualTo($"{((AssistantTextItem)items[^2]).Text}\n\n{detail}");
                var lastContainer = list.ContainerFromIndex(items.Count - 1)!;
                var last = lastContainer.GetVisualDescendants().OfType<ChatMessageRow>().Single();
                var lastProse = last.GetVisualDescendants().OfType<MarkdownView>().Single();
                var link = MarkdownViewHarness.Paragraphs(lastProse).Single();
                await Assert.That(link.TextLayout.TextLines.Count).IsGreaterThan(1);
                _ = PresentAndLocate(host, link);
                var glyph = link.TextLayout.HitTestTextPosition(lead.Length);
                var linkPoint = link.TranslatePoint(new Point(glyph.X + link.Padding.Left + 2,
                    glyph.Y + link.Padding.Top + glyph.Height / 2), host.Window)!.Value;
                var appendPositions = Positions();
                var lastTime = MessageTime(last);
                var lastCopy = Copy(last)!;
                var lastButton = lastCopy.FindControl<Button>("CopyButton")!;
                async Task CheckWrappedRevealAsync() {
                    await Assert.That(lastTime.Opacity).IsEqualTo(1);
                    await Assert.That(lastCopy.Opacity).IsEqualTo(1);
                    var proseBottom = link.TranslatePoint(new Point(0, link.Bounds.Height), last)!.Value.Y;
                    await Assert.That(lastTime.TranslatePoint(default, last)!.Value.Y).IsGreaterThanOrEqualTo(proseBottom);
                    await Assert.That(lastButton.TranslatePoint(default, last)!.Value.Y).IsGreaterThanOrEqualTo(proseBottom);
                    await Assert.That(Positions()).IsEquivalentTo(appendPositions, CollectionOrdering.Matching);
                }

                host.Window.MouseMove(linkPoint);
                host.Settle();
                await CheckWrappedRevealAsync();
                host.Window.MouseDown(linkPoint, MouseButton.Left);
                host.Window.MouseUp(linkPoint, MouseButton.Left);
                host.Settle();
                await Assert.That(host.Opener.Opened).IsEquivalentTo(new[] { "https://example.com/code" });
                host.Window.MouseMove(new Point(4, 4));
                lastButton.Focus(NavigationMethod.Tab);
                host.Settle();
                await Assert.That(lastButton.IsFocused).IsTrue();
                await CheckWrappedRevealAsync();
            } finally {
                await host.CloseAsync();
                AppearanceScope.ResetReading(reading);
                palette.TryApply(DesktopTheme.Light);
            }
        });

    /// The footer follows whatever row ends the reply, so a message the agent goes on from with a tool call
    /// keeps no space for it between the text and the card.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_reply_footer_moves_after_the_row_that_ends_it_and_leaves_no_space_under_the_text() =>
        RunOnUiAsync(async () => {
            var host = new Host(marks: false);
            try {
                var rows = (Avalonia.Collections.AvaloniaList<ChatItemViewModel>)host.Chat.Items;
                var text = new AssistantTextItem("Next, the pages in headless Chromium:", new ChatTimestamp("16:30", "2026-11-25 16:30"));
                rows.AddRange([new UserTurnItem("render them"), text]);
                host.Settle();
                var list = host.View.FindControl<ItemsControl>("ChatItems")!;
                var textRow = (ChatRowContainer)list.ContainerFromIndex(1)!;
                var ending = textRow.Bounds.Height;
                await Assert.That(textRow.Footer.IsVisible).IsTrue();

                var group = new ToolGroupItem();
                group.Add(new ToolCallItem("Bash", "", ToolCategory.Command));
                rows.Add(group);
                host.Settle();

                await Assert.That(textRow.Footer.IsVisible).IsFalse();
                await Assert.That(textRow.Bounds.Height).IsLessThan(ending);
                var groupRow = (ChatRowContainer)list.ContainerFromIndex(2)!;
                await Assert.That(groupRow.Footer.IsVisible).IsTrue();
                // Against the card, not past the gap the card keeps below itself.
                var card = groupRow.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("toolGroup"));
                var cardBottom = card.TranslatePoint(new Point(0, card.Bounds.Height), groupRow)!.Value.Y;
                await Assert.That(groupRow.Footer.Bounds.Top - cardBottom).IsEqualTo(4);
            } finally { await host.CloseAsync(); }
        });

    /// A whitespace-only message after the last tool call would be an empty row that took the reply's
    /// time and Copy from the message above it, where nothing can be hovered to reveal them.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_whitespace_only_message_adds_no_row_and_leaves_the_reply_its_actions() =>
        RunOnUiAsync(async () => {
            var host = new Host(marks: false);
            try {
                const string prompt = """{"type":"user","timestamp":"2026-11-02T09:04:00Z","message":{"role":"user","content":"review it"}}""";
                const string reply = """{"type":"assistant","timestamp":"2026-11-02T09:05:00Z","message":{"content":[{"type":"text","text":"The boundary checks match."}]}}""";
                const string blank = """{"type":"assistant","timestamp":"2026-11-02T09:06:00Z","message":{"content":[{"type":"text","text":"\n\n"}]}}""";
                await host.LoadAsync(Tmp.CreateFile("blank-tail.jsonl", [prompt, reply, ToolCallLine, ToolResultLine, blank]));

                await Assert.That(host.Chat.Items.OfType<AssistantTextItem>().Select(static item => item.Text)).IsEquivalentTo(["The boundary checks match."]);
                var last = host.View.GetVisualDescendants().OfType<ChatMessageRow>().Last();
                host.Window.MouseMove(PresentAndLocate(host, last.GetVisualDescendants().OfType<MarkdownView>().Single()));
                host.Settle();
                await Assert.That(Copy(last)!.Opacity).IsEqualTo(1);
                await Assert.That(Copy(last)!.FindAncestorOfType<ChatRowContainer>()!.DataContext).IsTypeOf<ToolGroupItem>();
            } finally { await host.CloseAsync(); }
        });

    /// A prompt's marks share the hidden row under its bubble with its time and Copy, read from Copy at the
    /// outer edge inwards, and the pointer reveals them there without first crossing the bubble.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Inactive_marks_reveal_with_time_and_copy() =>
        RunOnUiAsync(async () => {
            var reading = new DesktopReadingResources(Application.Current!);
            reading.Apply(new DesktopAppearancePreferences());
            var host = new Host();
            try {
                await host.LoadAsync(Tmp.CreateFile("message-marks.jsonl", [
                    """{"type":"user","timestamp":"2026-11-02T09:04:00Z","message":{"role":"user","content":"ok"}}""",
                ]));
                var row = host.View.GetVisualDescendants().OfType<ChatMessageRow>().Single();
                var markButtons = row.GetVisualDescendants().OfType<Button>().ToArray();
                var topic = markButtons.Single(b => b.Classes.Contains("topicHere"));
                var bookmark = markButtons.Single(b => b.Classes.Contains("bookmarkHere"));
                var time = MessageTime(row);
                var copy = Copy(row)!;
                var body = row.GetVisualDescendants().OfType<MarkdownView>().Single();
                var bodyBottom = body.TranslatePoint(new Point(0, body.Bounds.Height), row)!.Value.Y;
                var parts = new (string Name, Control Part)[] { ("Time", time), ("Topic", topic), ("Bookmark", bookmark), ("Copy", copy) };
                await Assert.That(parts.OrderByDescending(p => p.Part.TranslatePoint(default, row)!.Value.X).Select(p => p.Name))
                    .IsEquivalentTo(["Copy", "Bookmark", "Topic", "Time"], CollectionOrdering.Matching);
                await Assert.That(new Control[] { copy, bookmark, topic, time }.All(part => part.TranslatePoint(default, row)!.Value.Y >= bodyBottom)).IsTrue();

                var blank = row.TranslatePoint(new Point(2, row.Bounds.Height / 2), host.Window)!.Value;
                host.Window.MouseMove(blank);
                host.Settle();
                await Assert.That(new[] { time.Opacity, copy.Opacity, topic.Opacity, bookmark.Opacity }).IsEquivalentTo([0d, 0d, 0d, 0d]);

                host.Window.MouseMove(PresentAndLocate(host, bookmark));
                host.Settle();
                await Assert.That(new[] { time.Opacity, copy.Opacity, topic.Opacity, bookmark.Opacity }).IsEquivalentTo([1d, 1d, 1d, 1d]);
                Click(host, bookmark);
                await Assert.That(host.Chat.Items.OfType<UserTurnItem>().Single().Bookmark).IsSameReferenceAs(host.Chat.Bookmarks.All.Single());

                host.Composer.Focus();
                host.Window.MouseMove(blank);
                host.Settle();
                await Assert.That(bookmark.Opacity).IsEqualTo(1);
                await Assert.That(time.Opacity).IsEqualTo(0);
                topic.Focus(NavigationMethod.Tab);
                host.Settle();
                await Assert.That(topic.IsFocused).IsTrue();
                await Assert.That(new[] { time.Opacity, copy.Opacity, topic.Opacity, bookmark.Opacity }).IsEquivalentTo([1d, 1d, 1d, 1d]);
            } finally {
                await host.CloseAsync();
                AppearanceScope.ResetReading(reading);
            }
        });

    /// A reply's marks sit once with its time and Copy, after its last row, read from Copy at the outer
    /// edge inwards, and mark the reply's first message, so a topic or bookmark starts where the reply does.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_replys_marks_follow_its_copy_and_mark_its_first_message() =>
        RunOnUiAsync(async () => {
            var reading = new DesktopReadingResources(Application.Current!);
            reading.Apply(new DesktopAppearancePreferences());
            var host = new Host();
            try {
                const string prompt = """{"type":"user","timestamp":"2026-11-02T09:04:00Z","message":{"role":"user","content":"review it"}}""";
                const string first = """{"type":"assistant","timestamp":"2026-11-02T09:05:00Z","message":{"content":[{"type":"text","text":"Checking the bounds."}]}}""";
                const string last = """{"type":"assistant","timestamp":"2026-11-02T09:06:00Z","message":{"content":[{"type":"text","text":"The boundary checks match."}]}}""";
                await host.LoadAsync(Tmp.CreateFile("reply-marks.jsonl", [prompt, first, ToolCallLine, ToolResultLine, last]));
                var messages = host.Chat.Items.OfType<AssistantTextItem>().ToArray();
                var footer = host.View.GetVisualDescendants().OfType<ReplyFooter>().Single(f => f.IsEffectivelyVisible);
                await Assert.That(footer.FindAncestorOfType<ChatRowContainer>()!.DataContext).IsSameReferenceAs(messages[^1]);
                var topic = footer.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("topicHere"));
                var bookmark = footer.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("bookmarkHere"));
                var copy = footer.GetVisualDescendants().OfType<MessageCopyButton>().Single();
                var time = footer.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("messageTime"));
                var parts = new (string Name, Control Part)[] { ("Time", time), ("Topic", topic), ("Bookmark", bookmark), ("Copy", copy) };
                await Assert.That(parts.OrderBy(p => p.Part.TranslatePoint(default, footer)!.Value.X).Select(p => p.Name))
                    .IsEquivalentTo(["Copy", "Bookmark", "Topic", "Time"], CollectionOrdering.Matching);
                // Neither message row keeps marks of its own.
                await Assert.That(host.View.GetVisualDescendants().OfType<ChatMessageRow>().Where(row => row.DataContext is AssistantTextItem)
                    .SelectMany(row => row.GetVisualDescendants().OfType<Button>())
                    .Any(b => b.Classes.Contains("topicHere") || b.Classes.Contains("bookmarkHere"))).IsFalse();

                host.Window.MouseMove(PresentAndLocate(host, bookmark));
                host.Settle();
                await Assert.That(new[] { time.Opacity, copy.Opacity, topic.Opacity, bookmark.Opacity }).IsEquivalentTo([1d, 1d, 1d, 1d]);
                Click(host, bookmark);
                await Assert.That(messages[0].Bookmark).IsSameReferenceAs(host.Chat.Bookmarks.All.Single());
                await Assert.That(messages[^1].Bookmark).IsNull();

                Click(host, topic);
                await Assert.That(messages[0].StartsTopic).IsTrue();
                await Assert.That(messages[^1].StartsTopic).IsFalse();
                var topicAt = host.Chat.Items.IndexOf(host.Chat.Items.OfType<ChatTopicItem>().Single());
                await Assert.That(host.Chat.Items[topicAt + 1]).IsSameReferenceAs(messages[0]);
            } finally {
                await host.CloseAsync();
                AppearanceScope.ResetReading(reading);
            }
        });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Message_metadata_follows_keyboard_and_native_context_flyouts() =>
        RunOnUiAsync(async () => {
            var reading = new DesktopReadingResources(Application.Current!);
            reading.Apply(new DesktopAppearancePreferences());
            var host = new Host(marks: false);
            try {
                await host.LoadAsync(Tmp.CreateFile("message-menu.jsonl", [
                    """{"type":"user","timestamp":"2026-11-02T09:04:00Z","message":{"role":"user","content":"ok"}}""",
                    """{"type":"assistant","timestamp":"2026-11-02T09:05:00Z","message":{"content":[{"type":"text","text":"See [docs](https://example.com/docs)."}]}}""",
                ]));
                var rows = host.View.GetVisualDescendants().OfType<ChatMessageRow>().ToArray();
                var prompt = Copy(rows[0])!;
                var copyButton = prompt.FindControl<Button>("CopyButton")!;
                copyButton.Focus(NavigationMethod.Tab);
                host.Settle();
                await Assert.That(MessageTime(rows[0]).Opacity).IsEqualTo(1);
                await Assert.That(prompt.Opacity).IsEqualTo(1);
                await Assert.That(ControlAutomationPeer.CreatePeerForElement(MessageAuthor(rows[0])!).GetName()).IsEqualTo("You");
                await Assert.That(ControlAutomationPeer.CreatePeerForElement(MessageTime(rows[0])).GetHelpText()).IsEqualTo(rows[0].Timestamp!.Tip);
                await Assert.That(ControlAutomationPeer.CreatePeerForElement(copyButton).GetHelpText()).IsEqualTo(rows[0].AccessibleMetadata);
                PaneCycle.Attach(host.Window);
                host.Press(PhysicalKey.F6);
                await Assert.That(host.Composer.IsFocused).IsTrue();
                host.Window.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.Shift);
                await Assert.That(copyButton.IsFocused).IsTrue();
                host.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
                host.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
                await prompt.PendingCopyForTesting!;
                await Assert.That(await host.Window.Clipboard!.TryGetTextAsync()).IsEqualTo("ok");
                await Assert.That(copyButton.IsFocused).IsTrue();

                host.Press(PhysicalKey.ArrowDown);
                var assistant = rows[1];
                await Assert.That(assistant.IsKeyboardFocusWithin).IsTrue();
                await Assert.That(MessageTime(assistant).Opacity).IsEqualTo(1);
                await Assert.That(ToolTip.GetTip(MessageTime(assistant))).IsEqualTo(assistant.AccessibleMetadata);
                await Assert.That(ControlAutomationPeer.CreatePeerForElement(Copy(assistant)!.FindControl<Button>("CopyButton")!).GetHelpText())
                    .IsEqualTo(assistant.AccessibleMetadata);
                await Assert.That(Copy(assistant)!.Flavor).IsEqualTo(MarkdownFlavor.Chat);
                var prose = assistant.GetVisualDescendants().OfType<MarkdownView>().Single();
                prose.SelectAll();
                var p = PresentAndLocate(host, prose.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("markdown-paragraph")));
                host.Window.MouseDown(p, MouseButton.Right);
                host.Window.MouseUp(p, MouseButton.Right);
                host.Settle();
                var menu = (Flyout)prose.ContextFlyout!;
                await Assert.That(menu.IsOpen).IsTrue();
                var panel = (StackPanel)menu.Content!;
                await Assert.That(panel.Children.OfType<TextBlock>()).IsEmpty();
                await Assert.That(panel.Children.OfType<Button>().Single(b => Equals(b.Content, "Copy selection")).IsEnabled).IsTrue();
                var whole = panel.Children.OfType<Button>().Single(b => Equals(b.Content, "Copy message"));
                await Assert.That(whole.IsVisible).IsTrue();
                whole.Focus(NavigationMethod.Tab);
                host.Window.MouseMove(new Point(4, 4));
                host.Settle();
                await Assert.That(menu.IsOpen).IsTrue();
                host.Press(PhysicalKey.Enter);
                host.Settle();
                await Assert.That(menu.IsOpen).IsFalse();
                await Assert.That(await host.Window.Clipboard!.TryGetTextAsync()).IsEqualTo("See [docs](https://example.com/docs).");

                // The reply's footer follows the keyboard like the prompt's: a click hands it to the pointer, a key takes it back.
                var replyCopy = Copy(assistant)!.FindControl<Button>("CopyButton")!;
                host.Composer.Focus();
                replyCopy.Focus(NavigationMethod.Tab);
                host.Settle();
                await Assert.That(Copy(assistant)!.Opacity).IsEqualTo(1);
                var replyPoint = PresentAndLocate(host, replyCopy);
                host.Window.MouseMove(replyPoint);
                host.Window.MouseDown(replyPoint, MouseButton.Left);
                host.Window.MouseUp(replyPoint, MouseButton.Left);
                host.Window.MouseMove(new Point(4, 4));
                host.Settle();
                await Assert.That(replyCopy.IsFocused).IsTrue();
                await Assert.That(Copy(assistant)!.Opacity).IsEqualTo(0);
                host.Press(PhysicalKey.Space);
                await Assert.That(Copy(assistant)!.Opacity).IsEqualTo(1);
                // Shift+F10 on the reply's Copy opens the menu of the reply's message.
                var messageMenu = (Flyout)assistant.ContextFlyout!;
                host.Window.KeyPressQwerty(PhysicalKey.F10, RawInputModifiers.Shift);
                host.Window.KeyReleaseQwerty(PhysicalKey.F10, RawInputModifiers.Shift);
                host.Settle();
                await Assert.That(messageMenu.IsOpen).IsTrue();
                await Assert.That(((StackPanel)messageMenu.Content!).Children.OfType<Button>().Single(b => Equals(b.Content, "Copy message")).IsVisible).IsTrue();
                host.Press(PhysicalKey.Escape);
                host.Settle();
                await Assert.That(messageMenu.IsOpen).IsFalse();
                // Focus comes back to the reply's Copy, and it is still shown.
                await Assert.That(replyCopy.IsFocused).IsTrue();
                await Assert.That(Copy(assistant)!.Opacity).IsEqualTo(1);

                host.Composer.Focus();
                copyButton.Focus(NavigationMethod.Tab);
                host.Window.KeyPressQwerty(PhysicalKey.F10, RawInputModifiers.Shift);
                host.Window.KeyReleaseQwerty(PhysicalKey.F10, RawInputModifiers.Shift);
                host.Settle();
                var rowMenu = (Flyout)rows[0].ContextFlyout!;
                await Assert.That(rowMenu.IsOpen).IsTrue();
                host.Press(PhysicalKey.Escape);
                host.Settle();
                await Assert.That(rowMenu.IsOpen).IsFalse();
                await Assert.That(copyButton.IsFocused).IsTrue();
                // The control the keyboard returned to stays visible.
                await Assert.That(Copy(rows[0])!.Opacity).IsEqualTo(1);

                // A click on the focused Copy hands it to the pointer: leaving the message hides it.
                var copyPoint = PresentAndLocate(host, copyButton);
                host.Window.MouseMove(copyPoint);
                host.Window.MouseDown(copyPoint, MouseButton.Left);
                host.Window.MouseUp(copyPoint, MouseButton.Left);
                host.Window.MouseMove(new Point(4, 4));
                host.Settle();
                await Assert.That(copyButton.IsFocused).IsTrue();
                await Assert.That(Copy(rows[0])!.Opacity).IsEqualTo(0);
                // A key on it hands it back to the keyboard.
                host.Press(PhysicalKey.Space);
                await Assert.That(Copy(rows[0])!.Opacity).IsEqualTo(1);
                // A tap on the keyboard-revealed Copy runs it, though the press hands the reveal away.
                await Copy(rows[0])!.PendingCopyForTesting!;
                await host.Window.Clipboard!.SetTextAsync("before the tap");
                using (var tap = host.Window.TouchBegin(copyPoint, RawInputModifiers.None))
                    host.Window.TouchEnd(tap, copyPoint, RawInputModifiers.None);
                // A copy that finishes at once returns the shared completed task, so the pending copy cannot tell
                // the tap's copy from an earlier one; the clipboard can.
                await WaitUntilAsync(async () => {
                    host.Settle();
                    return await host.Window.Clipboard!.TryGetTextAsync() == "ok";
                }, what: "the tap's copy on the clipboard");

                var tabs = 0;
                while (!host.Composer.IsFocused && tabs < 8) {
                    host.Press(PhysicalKey.Tab);
                    tabs++;
                }
                await Assert.That(host.Composer.IsFocused).IsTrue();
                copyButton.Focus(NavigationMethod.Tab);
                host.Window.KeyPressQwerty(PhysicalKey.F10, RawInputModifiers.Shift);
                host.Window.KeyReleaseQwerty(PhysicalKey.F10, RawInputModifiers.Shift);
                host.Settle();
                await Assert.That(rowMenu.IsOpen).IsTrue();
                await Assert.That(MessageTime(rows[0]).Opacity).IsEqualTo(1);
                await Assert.That(MessageAuthor(assistant)).IsNull();
            } finally {
                await host.CloseAsync();
                AppearanceScope.ResetReading(reading);
            }
        });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Attachment_only_metadata_survives_container_reuse() =>
        RunOnUiAsync(async () => {
            var reading = new DesktopReadingResources(Application.Current!);
            reading.Apply(new DesktopAppearancePreferences());
            var host = new Host(marks: false);
            try {
                var rows = (Avalonia.Collections.AvaloniaList<ChatItemViewModel>)host.Chat.Items;
                var time = new ChatTimestamp("10:41", "2026-11-23 10:41:00");
                var attachment = new UserTurnItem("", [new UserAttachment("synthetic.png", null)], time: time);
                rows.Add(attachment);
                host.Settle();
                var list = host.View.FindControl<ItemsControl>("ChatItems")!;
                var firstContainer = list.ContainerFromIndex(0)!;
                var first = host.View.GetVisualDescendants().OfType<ChatMessageRow>().Single();
                // Nothing in it can be copied as a message, so the row offers no menu of its own.
                await Assert.That(first.ContextFlyout).IsNull();
                await Assert.That(Copy(first)).IsNull();
                await Assert.That(first.AccessibleMetadata).IsEqualTo($"You · {time.Tip}");

                host.Composer.Focus();
                first.Focus(NavigationMethod.Tab);
                host.Settle();
                await Assert.That(first.IsFocused).IsTrue();
                await Assert.That(MessageTime(first).Opacity).IsEqualTo(1);
                var replacements = Enumerable.Range(0, 80)
                    .Select(i => new UserTurnItem($"Next message {i}", time: new ChatTimestamp("11:00", $"Replacement {i}"))).ToArray();
                host.Composer.Focus();
                rows[0] = replacements[0];
                host.Settle();
                var recycled = list.ContainerFromIndex(0)!;
                await Assert.That(recycled).IsSameReferenceAs(firstContainer);
                var rebound = recycled.GetVisualDescendants().OfType<ChatMessageRow>().Single();
                await Assert.That(rebound).IsSameReferenceAs(first);
                await Assert.That(rebound.AccessibleMetadata).IsEqualTo("You · Replacement 0");
                await Assert.That(rebound.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "synthetic.png" && t.IsEffectivelyVisible)).IsFalse();

                rows.AddRange(replacements.Skip(1));
                host.Settle();
                host.Scroll.ScrollToEnd();
                host.Settle();
                var start = list.GetRealizedContainers().Select(list.IndexFromContainer).Min();
                await Assert.That(start).IsGreaterThan(0);
                var nextUnrealized = start - 1;
                await Assert.That(list.ContainerFromIndex(nextUnrealized)).IsNull();
                var previousCopy = list.ContainerFromIndex(start)!.GetVisualDescendants()
                    .OfType<ChatMessageRow>().Single().CopyAction!.FindControl<Button>("CopyButton")!;
                previousCopy.Focus(NavigationMethod.Tab);
                host.Press(PhysicalKey.ArrowUp);
                host.Settle();
                var realized = list.ContainerFromIndex(nextUnrealized)!;
                await Assert.That(realized.IsKeyboardFocusWithin).IsTrue();
                var nextRow = realized.GetVisualDescendants().OfType<ChatMessageRow>().Single();
                await Assert.That(MessageTime(nextRow).Opacity).IsEqualTo(1);
                await Assert.That(MessageTime(nextRow).Text).IsEqualTo("11:00");
                await Assert.That(nextRow.AccessibleMetadata).IsEqualTo($"You · Replacement {nextUnrealized}");
            } finally {
                await host.CloseAsync();
                AppearanceScope.ResetReading(reading);
            }
        });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_pressed_message_action_keeps_its_pointer_through_a_far_jump() =>
        RunOnUiAsync(async () => {
            var reading = new DesktopReadingResources(Application.Current!);
            reading.Apply(new DesktopAppearancePreferences());
            var host = new Host();
            try {
                var rows = (Avalonia.Collections.AvaloniaList<ChatItemViewModel>)host.Chat.Items;
                rows.AddRange(Enumerable.Range(0, 200).Select(i => new UserTurnItem($"Prompt {i}")));
                host.Settle();
                var list = host.View.FindControl<ItemsControl>("ChatItems")!;
                var row = list.GetRealizedContainers().SelectMany(c => c.GetVisualDescendants())
                    .OfType<ChatMessageRow>().First(r => r.TranslatePoint(default, host.Scroll)!.Value.Y >= 0);
                var message = row.DataContext;
                var body = row.GetVisualDescendants().OfType<MarkdownView>().Single();
                host.Window.MouseMove(PresentAndLocate(host, body));
                var copy = Copy(row)!.FindControl<Button>("CopyButton")!;
                var point = PresentAndLocate(host, copy);
                IPointer? pointer = null;
                copy.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer,
                    RoutingStrategies.Tunnel, handledEventsToo: true);
                host.Window.MouseMove(point);
                host.Window.MouseDown(point, MouseButton.Left);
                var pressedTarget = pointer?.Captured as Visual;
                await Assert.That(pressedTarget == copy || pressedTarget is not null && copy.IsVisualAncestorOf(pressedTarget)).IsTrue();
                host.Composer.Focus();
                list.ScrollIntoView(100);
                host.Settle();
                list.ScrollIntoView(120);
                host.Settle();
                await Assert.That(pointer!.Captured).IsSameReferenceAs(pressedTarget);
                await Assert.That(copy.DataContext).IsSameReferenceAs(message);
                host.Window.MouseUp(point, MouseButton.Left);
                await Assert.That(pointer.Captured).IsNull();
            } finally {
                await host.CloseAsync();
                AppearanceScope.ResetReading(reading);
            }
        });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Transcript_far_jumps_rebind_visible_actions_and_discard_removed_messages() =>
        RunOnUiAsync(async () => {
            var reading = new DesktopReadingResources(Application.Current!);
            reading.Apply(new DesktopAppearancePreferences());
            var host = new Host();
            try {
                var rows = (Avalonia.Collections.AvaloniaList<ChatItemViewModel>)host.Chat.Items;
                var sender = new SenderLabel(default, null) { Title = "First participant" };
                var image = Tmp.CreateFile("synthetic-preview.svg",
                    """<svg xmlns="http://www.w3.org/2000/svg" width="24" height="16"><rect width="24" height="16" fill="blue" /></svg>""");
                var first = new UserTurnItem("First prompt", [new UserAttachment("synthetic-preview.svg", image)],
                    sender, new ChatTimestamp("10:00", "First timestamp"));
                var tool = new ToolCallItem("Bash", "echo current", ToolCategory.Command, label: "Run") { PreviewPath = image };
                const string reply = "Current **reply** with a [link](https://example.com/current).";
                rows.AddRange(Enumerable.Range(0, 320).Select(i => i % 2 == 0
                    ? (ChatItemViewModel)new UserTurnItem($"Prompt {i}")
                    : new AssistantTextItem($"Reply {i}")));
                rows[0] = first;
                rows[160] = new UserTurnItem("Current prompt", time: new ChatTimestamp("11:00", "Current timestamp"));
                rows[161] = new AssistantTextItem(reply);
                rows[162] = tool;
                host.Settle();
                WheelUp(host);
                host.Settle();

                var list = host.View.FindControl<ItemsControl>("ChatItems")!;
                ChatMessageRow Message(int index) => list.ContainerFromIndex(index)!.GetVisualDescendants()
                    .OfType<ChatMessageRow>().Single();
                MarkdownView Body(int index) => Message(index).GetVisualDescendants().OfType<MarkdownView>().Single();
                void Jump(int index) {
                    list.ScrollIntoView(index);
                    host.Settle();
                }

                var attachment = Message(0).GetVisualDescendants().OfType<ToolImagePreview>().Single();
                await attachment.Loading;
                await Assert.That(attachment.CanCopyImage).IsTrue();
                var firstBody = Body(0);
                firstBody.SelectAll();
                var oldCopy = Copy(Message(0))!.FindControl<Button>("CopyButton")!;
                oldCopy.Focus(NavigationMethod.Tab);
                host.Settle();
                Jump(160);
                await Assert.That(oldCopy.IsFocused).IsTrue();
                await Assert.That(firstBody.Text).IsEqualTo(first.Text);
                host.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
                host.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
                await Copy(Message(0))!.PendingCopyForTesting!;
                await Assert.That(await host.Window.Clipboard!.TryGetTextAsync()).IsEqualTo(first.Text);
                await Assert.That(Body(160).HasSelection).IsFalse();
                await Assert.That(Body(161).Text).IsEqualTo(reply);

                host.Composer.Focus();
                Jump(0);
                Jump(160);
                await Assert.That(host.Composer.IsFocused).IsTrue();
                await Assert.That(attachment.CanCopyImage).IsFalse();
                await Assert.That(MessageTime(Message(160)).Text).IsEqualTo("11:00");
                sender.Title = "Former participant";
                await Assert.That(MessageAuthor(Message(160))!.Text).IsEqualTo("You");
                var copy = Copy(Message(161))!;
                copy.FindControl<Button>("CopyButton")!.Focus(NavigationMethod.Tab);
                host.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
                host.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
                await copy.PendingCopyForTesting!;
                // The tool call in place of the next prompt keeps the reply open through the message after it.
                await Assert.That(await host.Window.Clipboard!.TryGetTextAsync()).IsEqualTo($"{reply}\n\nReply 163");

                Jump(162);
                var toolButton = list.ContainerFromIndex(162)!.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == "ToolRowToggle");
                Click(host, toolButton);
                await Assert.That(tool.IsExpanded).IsTrue();
                host.Composer.Focus();
                Jump(0);
                Jump(162);
                var inspection = list.ContainerFromIndex(162)!.GetVisualDescendants().OfType<Border>()
                    .Single(border => border.Name == "ToolInspection");
                await Assert.That(inspection.IsEffectivelyVisible).IsTrue();
                var toolImage = list.ContainerFromIndex(162)!.GetVisualDescendants().OfType<ToolImagePreview>().Single();
                await toolImage.Loading;
                await Assert.That(toolImage.CanCopyImage).IsTrue();

                Jump(160);
                var removedCopy = Copy(Message(160))!.FindControl<Button>("CopyButton")!;
                removedCopy.Focus(NavigationMethod.Tab);
                // A density change relays the transcript out under the focused action.
                reading.Apply(new DesktopAppearancePreferences(DesktopDensity.Compact));
                host.Settle();
                await Assert.That(removedCopy.IsFocused).IsTrue();
                await Assert.That(MessageTime(Message(160)).Text).IsEqualTo("11:00");
                host.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
                host.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
                await Copy(Message(160))!.PendingCopyForTesting!;
                await Assert.That(await host.Window.Clipboard!.TryGetTextAsync()).IsEqualTo("Current prompt");
                rows.Clear();
                rows.Add(new AssistantTextItem("Replacement feed"));
                host.Settle();
                await Assert.That(removedCopy.IsFocused).IsFalse();
                await Assert.That(toolImage.CanCopyImage).IsFalse();
                await Assert.That(host.View.GetVisualDescendants().OfType<MarkdownView>().Select(view => view.Text ?? ""))
                    .IsEquivalentTo(["Replacement feed"]);
            } finally {
                await host.CloseAsync();
                AppearanceScope.ResetReading(reading);
            }
        });


    // A prompt's time and Copy sit in its row; a reply's in the footer after the reply's last row.
    static IEnumerable<Visual> RowAndFooter(ChatMessageRow row) {
        yield return row;
        if (row.DataContext is not ChatItemViewModel { Reply: { } reply } || row.FindAncestorOfType<ItemsControl>() is not { } list) yield break;
        foreach (var container in list.GetRealizedContainers().OfType<ChatRowContainer>()) {
            if (container.DataContext is ChatItemViewModel { EndsReply: true } end && ReferenceEquals(end.Reply, reply))
                yield return container.Footer;
        }
    }

    static TextBlock MessageTime(ChatMessageRow row) =>
        RowAndFooter(row).SelectMany(static part => part.GetVisualDescendants()).OfType<TextBlock>()
            .Single(t => t.Classes.Contains("messageTime") && t.IsEffectivelyVisible);

    static MessageCopyButton? Copy(ChatMessageRow row) =>
        RowAndFooter(row).SelectMany(static part => part.GetVisualDescendants()).OfType<MessageCopyButton>()
            .FirstOrDefault(copy => copy is { IsEffectivelyVisible: true, Text.Length: > 0 });

    // Only a prompt can come from another participant, so only a prompt has a place for a name.
    static TextBlock? MessageAuthor(ChatMessageRow row) =>
        row.GetVisualDescendants().OfType<TextBlock>().SingleOrDefault(t => t.Classes.Contains("messageAuthor"));

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Names_other_participants_alongside_time_and_copy() =>
        RunOnUiAsync(async () => {
            var reading = new DesktopReadingResources(Application.Current!);
            reading.Apply(new DesktopAppearancePreferences());
            var host = new Host(marks: false);
            try {
                var timestamp = new ChatTimestamp("10:41", "2026-11-23 10:41:00");
                var other = new SenderLabel(default, null);
                var rows = (Avalonia.Collections.AvaloniaList<ChatItemViewModel>)host.Chat.Items;
                rows.Add(new UserTurnItem("I can take the next check.", sender: other, time: timestamp));
                rows.Add(new AssistantTextItem("I will wait for the result."));
                host.Settle();
                var messages = host.View.GetVisualDescendants().OfType<ChatMessageRow>().ToArray();
                var user = messages[0];
                var assistant = messages[1];
                var author = MessageAuthor(user)!;
                await Assert.That(author.IsEffectivelyVisible).IsFalse();
                await Assert.That(MessageAuthor(assistant)).IsNull();
                other.Title = "Riley";
                other.IsOtherParticipant = true;
                host.Settle();
                await Assert.That(author.Text).IsEqualTo("Riley");
                await Assert.That(author.IsEffectivelyVisible).IsTrue();
                var time = MessageTime(user);
                var restBounds = user.Bounds;
                host.Window.MouseMove(PresentAndLocate(host, user.GetVisualDescendants().OfType<MarkdownView>().Single()));
                host.Settle();
                await Assert.That(user.Bounds).IsEqualTo(restBounds);
                await Assert.That(author.IsEffectivelyVisible).IsTrue();
                await Assert.That(time.Opacity).IsEqualTo(1);
                var prose = user.GetVisualDescendants().OfType<MarkdownView>().Single();
                await Assert.That(time.TranslatePoint(default, user)!.Value.Y)
                    .IsGreaterThanOrEqualTo(prose.TranslatePoint(new Point(0, prose.Bounds.Height), user)!.Value.Y);
                await Assert.That(Copy(user)!.Opacity).IsEqualTo(1);
            } finally {
                await host.CloseAsync();
                AppearanceScope.ResetReading(reading);
            }
        });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Copying_a_whole_message_twice_emits_two_nonempty_live_receipts() =>
        RunOnUiAsync(async () => {
            var reading = new DesktopReadingResources(Application.Current!);
            Host? host = null;
            try {
                reading.Apply(new DesktopAppearancePreferences());
                host = new Host(show: false, marks: false);
                var live = new TextBlock { Width = 1, Height = 1, Opacity = 0, IsHitTestVisible = false };
                AutomationProperties.SetLiveSetting(live, AutomationLiveSetting.Polite);
                var names = new NameScope();
                names.Register(LiveAnnouncer.PoliteName, live);
                NameScope.SetNameScope(host.Window, names);
                host.Window.Content = null;
                host.Window.Content = new Panel { Children = { host.View, live } };
                var peer = ControlAutomationPeer.CreatePeerForElement(live);
                var announcements = new List<string>();
                peer.PropertyChanged += (_, e) => {
                    if (e.Property == AutomationElementIdentifiers.NameProperty && peer.GetLiveSetting() == AutomationLiveSetting.Polite)
                        announcements.Add(peer.GetName());
                };
                host.Show();
                await host.LoadAsync(Tmp.CreateFile("copy-receipt.jsonl", [UserLine]));
                var action = host.View.GetVisualDescendants().OfType<MessageCopyButton>().Single(c => c.IsEffectivelyVisible);
                var button = action.FindControl<Button>("CopyButton")!;
                var clipboard = host.Window.Clipboard!;
                for (var repeat = 0; repeat < 2; repeat++) {
                    await clipboard.SetTextAsync("clipboard sentinel");
                    host.Window.MouseMove(PresentAndLocate(host, button));
                    Click(host, button);
                    await action.PendingCopyForTesting!;
                    await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo("hello");
                }
                await Assert.That(announcements).IsEquivalentTo(["Copied", "Copied"], CollectionOrdering.Matching);
            } finally {
                try {
                    if (host is not null) await host.CloseAsync();
                } finally {
                    AppearanceScope.ResetReading(reading);
                }
            }
        });

    /// Pins the fold: settled calls become one summary line, live calls stay as rows, and a click
    /// on the summary reveals every call and hides them again.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_group_folds_settled_calls_into_a_summary_and_expands_on_click() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("fold.jsonl", [ToolCallLine, ToolResultLine, ReadCallLine, ReadResultLine, CallLine(3)]));

            await Assert.That(host.Chat.Items).Count().IsEqualTo(1);
            var summary = Summary(host.View);
            await Assert.That(summary.IsVisible).IsTrue();
            await Assert.That(OnlyGroup(host).Summary).IsEqualTo("Ran a command, read a file");
            await Assert.That(summary.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text))
                .Contains("Ran a command, read a file");
            await Assert.That(ToolRows(host.View)).Count().IsEqualTo(1);
            await Assert.That(((ToolCallItem)ToolRows(host.View)[0].DataContext!).Outcome).IsEqualTo(ToolOutcome.Running);
            var card = host.View.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("toolGroup"));
            await Assert.That(card.Classes.Contains("folded")).IsTrue();
            var foldedGap = card.Margin.Bottom;

            Click(host, summary);
            await Assert.That(OnlyGroup(host).IsExpanded).IsTrue();
            await Assert.That(OnlyGroup(host).Summary).IsEqualTo("Ran a command, read a file");
            await Assert.That(ToolRows(host.View)).Count().IsEqualTo(3);
            await Assert.That(card.Classes.Contains("folded")).IsFalse();
            await Assert.That(card.Margin.Bottom).IsGreaterThan(foldedGap);

            Click(host, summary);
            await Assert.That(OnlyGroup(host).IsExpanded).IsFalse();
            await Assert.That(OnlyGroup(host).Summary).IsEqualTo("Ran a command, read a file");
            await Assert.That(ToolRows(host.View)).Count().IsEqualTo(1);
            await host.CloseAsync();
        });
    }

    /// A lone settled call is the row itself — no "Ran a command" summary, but a kind chip names it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_single_settled_call_shows_the_row_without_a_summary() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("one.jsonl", [ToolCallLine, ToolResultLine]));
            await Assert.That(OnlyGroup(host).ShowsSummaryHeader).IsFalse();
            await Assert.That(OnlyGroup(host).ShowsKindChip).IsTrue();
            await Assert.That(OnlyGroup(host).KindChip).IsEqualTo("Command");
            await Assert.That(SummaryOrNull(host.View)?.IsVisible ?? false).IsFalse();
            host.Settle();
            var header = host.View.GetVisualDescendants().OfType<ChatKindHeader>()
                .Single(h => h.IsEffectivelyVisible);
            await Assert.That(header.Label).IsEqualTo("Command");
            await Assert.That(header.IconKind).IsNotNull();
            var chip = host.View.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Classes.Contains("toolKindChip") && t.IsEffectivelyVisible);
            await Assert.That(chip.Text).IsEqualTo("Command");
            await Assert.That(ToolRows(host.View)).Count().IsEqualTo(1);
            await Assert.That(((ToolCallItem)ToolRows(host.View)[0].DataContext!).Outcome).IsEqualTo(ToolOutcome.Done);
            await host.CloseAsync();
        });
    }

    /// A group with nothing settled has no summary line at all.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_group_of_only_live_calls_shows_rows_and_no_summary() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("live.jsonl", [ToolCallLine, ReadCallLine]));
            await Assert.That(SummaryOrNull(host.View)?.IsVisible ?? false).IsFalse();
            await Assert.That(ToolRows(host.View)).Count().IsEqualTo(2);
            await host.CloseAsync();
        });
    }

    /// A click on a path raises the warning without toggling the row; only Open launches the file.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Clicking_a_path_warns_before_opening_the_file() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var target = Tmp.CreateFile("notes.md", "x");
            await host.LoadAsync(Tmp.CreateFile("path.jsonl", [ReadCallLine.Replace("\"/repo/x/src/a.cs\"", JsonSerializer.Serialize(target))]));
            var row = ToolRows(host.View).Single();
            var item = (ToolCallItem)row.DataContext!;
            var detail = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ToolRowDetail");
            await Assert.That(detail.Classes.Contains("openable")).IsTrue();

            Click(host, detail);
            await Assert.That(item.IsConfirmingOpen).IsTrue();
            await Assert.That(item.IsExpanded).IsFalse();
            await Assert.That(host.Opener.Opened).IsEmpty();

            Click(host, row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToolOpenConfirm"));
            await Assert.That(item.IsConfirmingOpen).IsFalse();
            await Assert.That(host.Opener.Opened).IsEquivalentTo(new[] { target });

            item.ToggleCommand.Execute().Subscribe();
            host.Settle();
            Click(host, row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToolOpenFile"));
            await Assert.That(item.IsConfirmingOpen).IsTrue();
            await Assert.That(host.Opener.Opened).Count().IsEqualTo(1);
            await host.CloseAsync();
        });
    }

    /// A failed group opens so the row error pills are in view; the summary header has none.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_failed_call_inside_a_multi_call_group_opens_the_group() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("fail.jsonl", [
                ToolCallLine, ToolErrorLine, ReadCallLine, ReadResultLine,
            ]));
            var group = OnlyGroup(host);
            await Assert.That(group.HasFailure).IsTrue();
            await Assert.That(group.IsExpanded).IsTrue();
            var summary = Summary(host.View);
            await Assert.That(summary.IsVisible).IsTrue();
            await Assert.That(summary.GetVisualDescendants().OfType<Border>()
                .Count(b => b.Classes.Contains("toolStatus") && b.IsVisible)).IsEqualTo(0);
            var pills = ToolRows(host.View)
                .Select(row => row.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("toolStatus") && b.IsVisible))
                .ToList();
            await Assert.That(pills).Count().IsEqualTo(2);
            await host.CloseAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_awaiting_row_shows_the_question_mark_and_stops_the_pulse() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("ask.jsonl", [ToolCallLine]));
            host.Permissions.Add(PermissionEntries.Entry("r1", "a1", toolUseId: "t1"));
            await WaitUntilAsync(() => OnlyGroup(host).Calls[0].IsAwaitingPermission, what: "the mark");
            host.Settle();
            var call = OnlyGroup(host).Calls[0];
            await Assert.That(call.IsRunning).IsFalse();
            await Assert.That(host.View.GetVisualDescendants().OfType<AppIcon>()
                .Count(icon => icon.DataContext is ToolCallItem &&
                               icon is { Kind: Lucide.Avalonia.LucideIconKind.CircleQuestionMark, IsEffectivelyVisible: true })).IsEqualTo(1);
            await Assert.That(host.View.GetVisualDescendants().OfType<Border>()
                .Count(b => b.Classes.Contains("toolRunning") && b.IsEffectivelyVisible)).IsEqualTo(0);
            // A pill that is not shown must not be on the clock either: an idle marker that still
            // ticks keeps the timer, and the window's render pass, alive for nothing.
            await Assert.That(host.View.GetVisualDescendants().OfType<Visual>().Any(PulseClock.GetIsActive)).IsFalse();
            await host.CloseAsync();
        });
    }

    /// Reasoning renders as collapsible muted Markdown under a Thinking header and left rule.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_thinking_row_renders_its_text_under_a_thinking_chip() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            const string line = """{"type":"assistant","message":{"content":[{"type":"thinking","thinking":"Checking `LaunchMarkers.HasEntry` next.\nSecond line."}]}}""";
            await host.LoadAsync(Tmp.CreateFile("think.jsonl", [line]));
            var item = (AssistantThinkingItem)host.Chat.Items.Single();
            await Assert.That(item.IsExpanded).IsTrue();
            await Assert.That(item.HeaderLabel).IsEqualTo("Thinking");

            var bodyBorder = host.View.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("thinkingBody"));
            await Assert.That(bodyBorder.IsEffectivelyVisible).IsTrue();
            await Assert.That(bodyBorder.GetVisualDescendants().OfType<TextBlock>()
                .Count(t => t.Classes.Contains("markdown-paragraph") && t.IsEffectivelyVisible)).IsEqualTo(1);

            item.Toggle();
            host.Settle();
            await Assert.That(item.IsExpanded).IsFalse();
            await Assert.That(item.HeaderLabel).IsEqualTo("Thinking · Checking LaunchMarkers.HasEntry next.");
            await Assert.That(bodyBorder.IsEffectivelyVisible).IsFalse();
            await host.CloseAsync();
        });
    }

    /// A bang fence in reasoning offers copy and no Run it. The same fence in the reply still does.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_thinking_bang_fence_has_no_run_button() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            const string thinking = """{"type":"assistant","message":{"content":[{"type":"thinking","thinking":"```bash\n! kcap agent ls\n```"}]}}""";
            const string reply = """{"type":"assistant","message":{"content":[{"type":"text","text":"```bash\n! kcap agent ls\n```"}]}}""";
            await host.LoadAsync(Tmp.CreateFile("think-run.jsonl", [thinking, reply]));

            var body = host.View.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("thinkingBody"));
            await Assert.That(body.GetVisualDescendants().OfType<Button>().Count(b => b.Classes.Contains("markdown-code-copy"))).IsEqualTo(1);
            await Assert.That(body.GetVisualDescendants().OfType<Button>().Any(b => b.Classes.Contains("markdown-code-run"))).IsFalse();
            await Assert.That(host.View.GetVisualDescendants().OfType<Button>().Count(b => b.Classes.Contains("markdown-code-run"))).IsEqualTo(1);
            await host.CloseAsync();
        });
    }

    /// A live row that is not waiting on permission shows the pulsing status pill.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_running_row_shows_the_pulsing_status_dot() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("run.jsonl", [ToolCallLine]));
            var call = OnlyGroup(host).Calls[0];
            await Assert.That(call.IsRunning).IsTrue();
            await Assert.That(call.HasDetail).IsTrue();
            var pulse = ToolRows(host.View)[0].GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("toolRunning") && b.IsVisible);
            await Assert.That(PulseClock.GetIsActive(pulse)).IsTrue();
            var rowLabel = ToolRows(host.View)[0].GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t is { Name: "ToolRowLabel", IsEffectivelyVisible: true });
            await Assert.That(rowLabel.Text).IsEqualTo("Ran command");
            await Assert.That(ToolRows(host.View)[0].GetVisualDescendants().OfType<TextBlock>()
                .Count(t => t is { IsEffectivelyVisible: true, Text: "ls -la" })).IsEqualTo(1);
            await host.CloseAsync();
        });
    }

    /// The inner lists mutate without an outer collection notification; follow-tail still reads
    /// the extent change.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Follow_tail_tracks_inner_group_growth_and_folding_and_leaves_a_scrolled_up_reader_alone() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("inner.jsonl", [.. Enumerable.Repeat(UserLine, 60), CallLine(1)]);
            await host.LoadAsync(path);
            await Assert.That(host.AtBottom()).IsTrue();

            await host.AppendLinesAndTickAsync(path, CallLine(2), CallLine(3));
            await Assert.That(host.Chat.Items).Count().IsEqualTo(61);
            await Assert.That(host.AtBottom()).IsTrue();

            await host.AppendLinesAndTickAsync(path, ResultLine(1));
            await Assert.That(host.AtBottom()).IsTrue();

            WheelUp(host);
            host.Settle();
            await Assert.That(host.Scroll.Offset.Y).IsEqualTo(0);
            await host.AppendLinesAndTickAsync(path, CallLine(4), ResultLine(2));
            await Assert.That(host.Scroll.Offset.Y).IsEqualTo(0);
            await host.CloseAsync();
        });
    }

    /// Expanding keeps the clicked header in place: the click is the reader's gesture and it
    /// lands above the bottom, so following stops until the reader returns to the bottom, when
    /// the next append follows again.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Expanding_the_trailing_group_keeps_the_offset_and_returning_to_the_bottom_resumes_following() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var lines = new List<string>(Enumerable.Repeat(UserLine, 60));
            for (var i = 1; i <= 30; i++) { lines.Add(CallLine(i)); lines.Add(ResultLine(i)); }
            var path = Tmp.CreateFile("expand.jsonl", lines.ToArray());
            await host.LoadAsync(path);
            await Assert.That(host.AtBottom()).IsTrue();
            var summary = Summary(host.View);
            var beforeY = SummaryViewportY(host, summary);

            Click(host, summary);
            host.Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(((ToolGroupItem)host.Chat.Items[^1]).IsExpanded).IsTrue();
            summary = Summary(host.View);
            await Assert.That(Math.Abs(SummaryViewportY(host, summary) - beforeY)).IsLessThan(2);
            await Assert.That(host.AtBottom()).IsFalse();

            host.Scroll.ScrollToEnd();
            host.Window.UpdateLayout();
            await host.AppendAndTickAsync(path, 5);
            Dispatcher.UIThread.RunJobs();
            host.Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(host.AtBottom()).IsTrue();
            await host.CloseAsync();
        });
    }

    static double SummaryViewportY(Host host, Button summary) =>
        summary.TranslatePoint(new Point(0, 0), host.Scroll)?.Y
        ?? throw new InvalidOperationException("the summary is not in the scroll viewer");

    /// A row that changes height makes the virtualizing panel drop its anchor and re-place every
    /// row from the average size, which jumps the reader off the bubble they just toggled.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Expanding_and_collapsing_a_group_keeps_its_header_where_it_was() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var lines = new List<string>(Enumerable.Repeat(UserLine, 40));
            for (var i = 1; i <= 30; i++) { lines.Add(CallLine(i)); lines.Add(ResultLine(i)); }
            lines.AddRange(Enumerable.Repeat(UserLine, 40));
            await host.LoadAsync(Tmp.CreateFile("mid.jsonl", lines.ToArray()));

            WheelUp(host);
            host.Settle();
            var items = host.View.FindControl<ItemsControl>("ChatItems")!;
            var group = host.Chat.Items.OfType<ToolGroupItem>().Single();
            items.ScrollIntoView(group);
            host.Settle();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            host.Window.UpdateLayout();

            var summary = Summary(host.View);
            var before = SummaryViewportY(host, summary);
            await Assert.That(before).IsGreaterThan(0);
            await Assert.That(before).IsLessThan(host.Scroll.Viewport.Height);

            Click(host, summary);
            host.Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(group.IsExpanded).IsTrue();
            summary = Summary(host.View);
            await Assert.That(Math.Abs(SummaryViewportY(host, summary) - before)).IsLessThan(2);

            Click(host, summary);
            host.Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(group.IsExpanded).IsFalse();
            summary = Summary(host.View);
            await Assert.That(Math.Abs(SummaryViewportY(host, summary) - before)).IsLessThan(2);
            await host.CloseAsync();
        });
    }

    /// An append that lands in the same dispatcher turn as the click shares its layout pass, so it
    /// is the reader's change too: the reader stays put, and only a later append, after they return
    /// to the bottom, follows.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_append_queued_behind_the_expansion_click_does_not_move_the_reader() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var lines = new List<string>(Enumerable.Repeat(UserLine, 60));
            for (var i = 1; i <= 30; i++) { lines.Add(CallLine(i)); lines.Add(ResultLine(i)); }
            var path = Tmp.CreateFile("race.jsonl", lines.ToArray());
            await host.LoadAsync(path);
            await Assert.That(host.AtBottom()).IsTrue();
            var summary = Summary(host.View);
            var beforeY = SummaryViewportY(host, summary);

            var origin = PresentAndLocate(host, summary);
            host.Window.MouseDown(origin, MouseButton.Left);
            host.Window.MouseUp(origin, MouseButton.Left);
            File.AppendAllLines(path, Enumerable.Repeat(UserLine, 5));
            host.Time.Advance(ChatTabViewModel.PollInterval);
            await (host.Chat.PendingReadForTesting ?? Task.CompletedTask);
            host.Settle();
            host.Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            await Assert.That(((ToolGroupItem)host.Chat.Items[^6]).IsExpanded).IsTrue();
            await Assert.That(host.Chat.Items).Count().IsEqualTo(66);
            summary = Summary(host.View);
            await Assert.That(Math.Abs(SummaryViewportY(host, summary) - beforeY)).IsLessThan(2);

            host.Scroll.ScrollToEnd();
            host.Window.UpdateLayout();
            await host.AppendAndTickAsync(path, 5);
            Dispatcher.UIThread.RunJobs();
            host.Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(host.AtBottom()).IsTrue();
            await host.CloseAsync();
        });
    }

    /// Expansion realizes every row; folding releases them again.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_thousand_call_group_realizes_on_expansion_and_releases_on_fold() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var lines = new List<string>();
            for (var i = 1; i <= 1000; i++) { lines.Add(CallLine(i)); lines.Add(ResultLine(i)); }
            lines.Add(CallLine(1001));
            await host.LoadAsync(Tmp.CreateFile("thousand.jsonl", lines.ToArray()));
            var items = host.View.FindControl<ItemsControl>("ChatItems")!;

            await Assert.That(host.Chat.Items).Count().IsEqualTo(1);
            await Assert.That(items.GetRealizedContainers().Count()).IsEqualTo(1);
            await Assert.That(ToolRows(host.View)).Count().IsEqualTo(1);

            OnlyGroup(host).Toggle();
            host.Settle();
            await Assert.That(ToolRows(host.View)).Count().IsEqualTo(1001);
            await Assert.That(items.GetRealizedContainers().Count()).IsEqualTo(1);

            OnlyGroup(host).Toggle();
            host.Settle();
            await Assert.That(ToolRows(host.View)).Count().IsEqualTo(1);
            await host.CloseAsync();
        });
    }

    /// Pins follow-tail against virtualization's estimate: an appended row far taller than the
    /// rows around it still leaves the reader at the real bottom once it is measured.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Follow_tail_lands_at_the_bottom_when_the_appended_row_is_taller_than_the_estimate() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("tall.jsonl", Enumerable.Repeat(UserLine, 60).ToArray());
            await host.LoadAsync(path);
            await Assert.That(host.AtBottom()).IsTrue();

            var reply = string.Join("\\n\\n", Enumerable.Range(1, 25).Select(i => $"Paragraph {i} of a long reply."));
            File.AppendAllLines(path, ["{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"" + reply + "\"}]}}"]);
            host.Time.Advance(ChatTabViewModel.PollInterval);
            await (host.Chat.PendingReadForTesting ?? Task.CompletedTask);
            host.Settle();

            await Assert.That(host.Chat.Items.Count).IsEqualTo(61);
            await Assert.That(host.AtBottom()).IsTrue();
            await host.CloseAsync();
        });
    }

    /// Pins the system note's surface: a muted card carrying the note as markdown, distinct from
    /// the user bubble and the assistant prose around it. A task notification starts folded, so
    /// its markdown renders only once opened.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_system_note_renders_as_a_muted_markdown_card() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("note.jsonl", [
                """{"type":"user","origin":{"kind":"task-notification"},"message":{"content":"<task-notification>\n<summary>Agent finished</summary>\n<result>\nAll **good**.\n</result>\n</task-notification>"}}""",
            ]));

            var card = host.View.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("systemNote"));
            List<TextBlock> Paragraphs() => card.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.Classes.Contains("markdown-paragraph") && t.IsEffectivelyVisible).ToList();
            await Assert.That(Paragraphs()).IsEmpty();

            Click(host, card.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("toolSummary")));
            host.Settle();
            await Assert.That(Paragraphs().Select(t => t.Inlines?.Text ?? t.Text ?? "")).IsEquivalentTo(new[] { "Agent finished", "All good." }, CollectionOrdering.Matching);
            await host.CloseAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Card_renders_with_its_buttons_and_leaves_the_list_when_empty() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await Assert.That(host.View.FindControl<Border>("NeedsYouRow")).IsNull();
            await Assert.That(host.Chat.Items.OfType<PendingCardItem>().Any()).IsFalse();

            host.Permissions.Add(PermissionEntries.Entry("r1", "a1", toolName: "Bash"));
            await WaitUntilAsync(() => host.Chat.Items.OfType<PendingCardItem>().Any(), what: "the card");
            Dispatcher.UIThread.RunJobs();
            var list = host.View.FindControl<ItemsControl>("ChatItems")!;
            var buttons = list.GetVisualDescendants().OfType<Button>().Select(b => b.Content?.ToString() ?? "").ToArray();
            await Assert.That(buttons).IsEquivalentTo(new[] { "Deny", "Allow always", "Allow" });

            host.Permissions.Remove("r1");
            await WaitUntilAsync(() => !host.Chat.Items.OfType<PendingCardItem>().Any(), what: "cleared");
            Dispatcher.UIThread.RunJobs();
            await Assert.That(list.GetVisualDescendants().OfType<Button>().Any(b => b.Content is "Allow")).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Permission_buttons_answer_by_pointer_and_by_keyboard() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                host.Permissions.Queue(PermissionResolveKind.Applied);
                host.Permissions.Queue(PermissionResolveKind.Applied);
                host.Permissions.Add(PermissionEntries.Entry("r1", "a1", toolName: "Bash"));
                await WaitUntilAsync(() => host.Chat.Items.OfType<PendingCardItem>().Any(), what: "the permission card");
                host.Settle();
                var deny = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Deny");
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                host.Settle();
                var origin = deny.TranslatePoint(new Point(deny.Bounds.Width / 2, deny.Bounds.Height / 2), host.Window)!.Value;
                host.Window.MouseMove(origin);
                host.Window.MouseDown(origin, MouseButton.Left);
                host.Settle();
                host.Window.MouseUp(origin, MouseButton.Left);
                await WaitUntilAsync(() => host.Permissions.Resolved.Count == 1, what: "Deny delivered");
                await Assert.That(host.Permissions.Resolved.Single().Answer).IsEqualTo(PermissionAnswer.Deny);

                host.Permissions.Add(PermissionEntries.Entry("r2", "a1", toolName: "Bash"));
                await WaitUntilAsync(() => host.Chat.Items.OfType<PendingCardItem>().Any(), what: "the next permission card");
                host.Settle();
                var allow = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Allow");
                allow.Focus();
                host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                await WaitUntilAsync(() => host.Permissions.Resolved.Count == 2, what: "Allow delivered");
                await Assert.That(host.Permissions.Resolved.Last().Answer).IsEqualTo(PermissionAnswer.Allow);
            } finally { await host.CloseAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Question_card_renders_options_other_and_coexists_with_a_permission_card() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            host.Permissions.Add(PermissionEntries.Entry("r1"));
            host.Permissions.Add(PermissionEntries.Question("q1"));
            host.Settle();

            // A plain-text button (Allow, Deny, Submit…) yields its Content directly; an option
            // button's Content is the Label/Description StackPanel, so its first TextBlock stands in.
            var buttons = host.View.GetVisualDescendants().OfType<Button>()
                .Select(b => b.Content as string ?? b.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text)
                .ToList();
            await Assert.That(buttons).Contains("Allow");
            await Assert.That(buttons).Contains("A");
            var otherBoxes = host.View.GetVisualDescendants().OfType<TextBox>()
                .Where(t => t.PlaceholderText == "Other…").ToList();
            await Assert.That(otherBoxes.Count).IsEqualTo(1);
            await Assert.That(host.View.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Pick")).IsTrue();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_pending_question_hides_the_tool_group_and_shows_only_the_centered_card() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("ask.jsonl", [
                """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"AskUserQuestion","input":{"questions":[{"question":"declare this"}]}}]}}""",
            ]));
            host.Permissions.Add(PermissionEntries.Question("q1",
                toolInputJson: """{"questions":[{"question":"declare this","header":"Missing tools","options":[{"label":"A"}]}]}"""));
            await WaitUntilAsync(() => host.Chat.Items.OfType<PendingCardItem>().Any(), what: "the card");
            host.Settle();

            var group = host.View.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("toolGroup"));
            var card = host.View.GetVisualDescendants().OfType<ContentControl>().Single(c => c.Classes.Contains("pendingCard"));
            await Assert.That(group.IsVisible).IsFalse();
            await Assert.That(((ToolGroupItem)group.DataContext!).SuppressedForPendingQuestion).IsTrue();
            await Assert.That(card.Classes.Contains("packsWithPrevious")).IsFalse();
            await host.CloseAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_question_card_after_prose_keeps_the_paragraph_gap() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("prose.jsonl", [UserLine]));
            host.Permissions.Add(PermissionEntries.Question("q1"));
            await WaitUntilAsync(() => host.Chat.Items.OfType<PendingCardItem>().Any(), what: "the card");
            host.Settle();

            var card = host.View.GetVisualDescendants().OfType<ContentControl>().Single(c => c.Classes.Contains("pendingCard"));
            await Assert.That(card.Classes.Contains("packsWithPrevious")).IsFalse();
            await Assert.That(card.Margin.Top).IsEqualTo(8);
            await host.CloseAsync();
        });
    }

    /// The Other field is a real input in the virtualizing list: a click must keep caret focus
    /// through layout, so follow-tail cannot recycle the row out from under the caret.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Other_keeps_focus_on_click() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("tall.jsonl", Enumerable.Repeat(UserLine, 40).ToArray()));
            host.Permissions.Add(PermissionEntries.Question("q1"));
            await WaitUntilAsync(() => host.Chat.Items.OfType<PendingCardItem>().Any(), what: "the card");
            host.Settle();

            var other = host.View.GetVisualDescendants().OfType<TextBox>().Single(t => t.PlaceholderText == "Other…");
            Click(host, other);
            host.Settle();
            await Assert.That(other.IsFocused).IsTrue();

            host.Window.KeyTextInput("mine");
            Dispatcher.UIThread.RunJobs();
            host.Settle();
            await Assert.That(other.IsFocused).IsTrue();
            await Assert.That(other.Text).IsEqualTo("mine");
            await Assert.That(((QuestionGroupViewModel)other.DataContext!).OtherText).IsEqualTo("mine");
            await host.CloseAsync();
        });
    }
    /// The Other field sits in a template nested inside the question card's, so its enabled state has
    /// to reach the card's rights across that template: without Answer questions it takes no text.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Other_follows_the_viewers_right_to_answer() {
        await RunOnUiAsync(async () => {
            using var permissions = new FakePermissionService();
            var rights = new BehaviorSubject<AgentViewerAccess>(
                AgentViewerAccess.From(new Capacitor.Remote.Models.AgentViewerRightsDto { Reaches = true }));
            using var card = new QuestionCardViewModel(PermissionEntries.ServerQuestion(), permissions, rights);
            var host = new ContentControl {
                Content = card, ContentTemplate = (IDataTemplate)Application.Current!.FindResource("QuestionCardTemplate")!,
            };
            var window = new Window { Content = host, Width = 600, Height = 600 };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var other = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.PlaceholderText == "Other…");
            var group = (QuestionGroupViewModel)other.DataContext!;
            await Assert.That(other.IsEnabled).IsFalse();
            other.Focus();
            window.KeyTextInput("not mine");
            Dispatcher.UIThread.RunJobs();
            await Assert.That(other.IsFocused).IsFalse();
            await Assert.That(string.IsNullOrEmpty(group.OtherText)).IsTrue();

            rights.OnNext(AgentViewerAccess.From(new Capacitor.Remote.Models.AgentViewerRightsDto { Reaches = true, AnswerQuestions = true }));
            Dispatcher.UIThread.RunJobs();
            await Assert.That(other.IsEnabled).IsTrue();
            other.Focus();
            window.KeyTextInput("mine");
            Dispatcher.UIThread.RunJobs();
            await Assert.That(other.IsFocused).IsTrue();
            await Assert.That(group.OtherText).IsEqualTo("mine");
            window.Close();
        });
    }

    static Button Option(Host host, string label) => host.View.GetVisualDescendants().OfType<Button>()
        .Single(b => b.Classes.Contains("option") && b.DataContext is QuestionOptionViewModel { Label: var l } && l == label);
    static List<Button> Steps(Host host) => host.View.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("step")).ToList();
    static bool Shows(Host host, string text) => host.View.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text && t.IsEffectivelyVisible);

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Tab_reaches_the_composer_in_the_same_presses_however_many_messages_show() {
        await RunOnUiAsync(async () => {
            async Task<(int Presses, bool ArrowMoved)> FromTranscriptAsync(int messages) {
                var host = new Host();
                try {
                    await host.LoadAsync(Tmp.CreateFile($"links-{messages}.jsonl", [.. Enumerable.Repeat(AssistantLinkLine, messages)]));
                    host.Settle();
                    var items = host.View.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == "ChatItems");
                    var first = items.GetVisualDescendants().OfType<Control>().First(c => c.Focusable && c.IsEffectivelyVisible);
                    first.Focus(NavigationMethod.Tab);
                    host.Press(PhysicalKey.ArrowDown);
                    var moved = host.Window.FocusManager?.GetFocusedElement() is Control now && !ReferenceEquals(now, first)
                        && now.GetVisualAncestors().Contains(items);
                    var presses = 0;
                    while (!host.Composer.IsFocused && presses < 40) {
                        host.Press(PhysicalKey.Tab);
                        presses++;
                    }
                    return (presses, moved);
                } finally { await host.CloseAsync(); }
            }

            var few = await FromTranscriptAsync(3);
            var many = await FromTranscriptAsync(12);
            await Assert.That(few.Presses).IsLessThan(40);
            await Assert.That(many.Presses).IsEqualTo(few.Presses);
            await Assert.That(few.ArrowMoved).IsTrue().Because("Down moves to the next message");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Delivery_status_changes_reach_the_live_peer_without_moving_focus() => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            var notice = new QueuedChatMessage("Try this", 0, 0, null, []);
            notice.SetDelivery("unconfirmed", null);
            var notices = host.View.FindControl<ItemsControl>("DeliveryNotices")!;
            notices.ItemsSource = new[] { notice };
            host.View.GetVisualDescendants().OfType<ScrollViewer>()
                .Single(scroll => ReferenceEquals(scroll.Content, notices)).IsVisible = true;
            host.Settle();
            host.Composer.Focus();

            var status = notices.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == AttachedAgentCopy.DeliveryUnknown);
            var peer = ControlAutomationPeer.CreatePeerForElement(status);
            var changes = new List<string?>();
            peer.PropertyChanged += (_, e) => {
                if (e.Property == AutomationElementIdentifiers.NameProperty && peer.GetLiveSetting() == AutomationLiveSetting.Assertive)
                    changes.Add(e.NewValue as string);
            };

            notice.SetDelivery("delivered", null);
            host.Settle();
            await Assert.That(changes).IsEquivalentTo(new string?[] { AttachedAgentCopy.Delivered });
            await Assert.That(host.Composer.IsFocused).IsTrue();
        } finally { await host.CloseAsync(); }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Transcript_arrows_scroll_only_when_a_message_takes_focus() => RunOnUiAsync(async () => {
        var start = new Button { Content = "First message" };
        var target = new Button { Content = "Next focusable message" };
        var rows = new Avalonia.Collections.AvaloniaList<Control> { start };
        for (var i = 0; i < 60; i++) rows.Add(new Border { Height = 80 });

        var scroll = new ScrollViewer { BringIntoViewOnFocusChange = false };
        var items = new ItemsControl {
            ItemsSource = rows,
            ItemsPanel = new FuncTemplate<Panel?>(() => new ChatVirtualizingPanel()),
            Template = new FuncControlTemplate<ItemsControl>((owner, names) => {
                var presenter = new ItemsPresenter { Name = "PART_ItemsPresenter", ItemsPanel = owner.ItemsPanel };
                names.Register(presenter.Name, presenter);
                scroll.Content = presenter;
                return scroll;
            }),
        };
        ChatTranscriptKeyboard.Attach(items);
        var window = new Window { Content = items, Width = 400, Height = 300 };
        void Settle() {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
        try {
            window.Show();
            Settle();
            start.Focus(NavigationMethod.Tab);
            Settle();
            var initial = scroll.Offset;

            window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            Settle();
            await Assert.That(start.IsFocused).IsTrue();
            await Assert.That(scroll.Offset).IsEqualTo(initial);

            rows[25] = target;
            Settle();
            await Assert.That(items.ContainerFromIndex(25)).IsNull();
            window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            Settle();
            await Assert.That(target.IsFocused).IsTrue();
            await Assert.That(scroll.Offset.Y).IsGreaterThan(initial.Y);
        } finally { window.Close(); }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_question_card_takes_focus_and_tabs_out() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            host.Composer.Focus();
            host.Permissions.Add(PermissionEntries.Question("q1",
                toolInputJson: """{"questions":[{"question":"Pick","options":[{"label":"Ship it (Recommended)","description":"do it"},{"label":"Wait"},{"label":"Later"}]}]}"""));
            await WaitUntilAsync(() => host.Chat.PendingCards.Count == 1, what: "the card");
            host.Settle();

            await WaitUntilAsync(() => host.Window.FocusManager?.GetFocusedElement() is Button b
                && b.Classes.Contains("option") && b.Classes.Contains(":focus-visible")
                && b.DataContext is QuestionOptionViewModel { Label: "Ship it (Recommended)" }, what: "focus on the first option");
            var first = (Button)host.Window.FocusManager.GetFocusedElement()!;
            var second = Option(host, "Wait");
            await Assert.That(first.Classes.Contains(":focus-visible")).IsTrue();
            await Assert.That(first.GetVisualDescendants().OfType<TextBlock>().Any(t => t is { Text: "Ship it (Recommended)", IsEffectivelyVisible: true })).IsTrue();

            host.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Shift);
            var shifted = host.Window.FocusManager.GetFocusedElement();
            await Assert.That(shifted is Button { Classes: var classes } && classes.Contains("option")).IsFalse();
            await Assert.That(shifted is TextBox { PlaceholderText: "Other…" }).IsFalse();
            first.Focus();

            host.Press(PhysicalKey.ArrowDown);
            await Assert.That(host.Window.FocusManager.GetFocusedElement()).IsSameReferenceAs(second);
            await Assert.That(((QuestionOptionViewModel)second.DataContext!).IsSelected).IsFalse();
            await Assert.That(host.Chat.PendingCards.Count).IsEqualTo(1);

            host.Press(PhysicalKey.Digit1);
            await Assert.That(host.Window.FocusManager.GetFocusedElement()).IsSameReferenceAs(first);
            await Assert.That(((QuestionOptionViewModel)first.DataContext!).IsSelected).IsFalse();

            host.Press(PhysicalKey.Tab);
            await Assert.That(host.Window.FocusManager.GetFocusedElement()).IsSameReferenceAs(second);
            host.Press(PhysicalKey.Tab);
            host.Press(PhysicalKey.Tab);
            var other = host.View.GetVisualDescendants().OfType<TextBox>().Single(t => t.PlaceholderText == "Other…");
            await Assert.That(host.Window.FocusManager.GetFocusedElement()).IsSameReferenceAs(other);

            var focused = host.Window.FocusManager.GetFocusedElement();
            for (var i = 0; i < 8 && !ReferenceEquals(focused, host.Composer); i++) {
                host.Press(PhysicalKey.Tab);
                focused = host.Window.FocusManager.GetFocusedElement();
            }
            await Assert.That(focused).IsSameReferenceAs(host.Composer);
            await host.CloseAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Next_and_back_move_focus_with_the_question() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            host.Permissions.Add(PermissionEntries.Question("q1",
                toolInputJson: """{"questions":[{"question":"Tags","multiSelect":true,"options":[{"label":"X"},{"label":"Y"}]},{"question":"Pick","options":[{"label":"A"},{"label":"B"}]}]}"""));
            host.Settle();
            var first = Option(host, "X");
            await WaitUntilAsync(() => ReferenceEquals(host.Window.FocusManager?.GetFocusedElement(), first), what: "the first option");
            Click(host, first);
            await WaitUntilAsync(() => ((QuestionOptionViewModel)first.DataContext!).IsSelected, what: "selected");

            var card = (QuestionCardViewModel)host.Chat.PendingCards.Single();
            var next = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Next");
            // Headless pointer events do not focus, so the focus a real activation gives the button is applied by hand.
            next.Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            await WaitUntilAsync(() => card.CurrentIndex == 1, what: "the next question");
            host.Settle();
            var second = Option(host, "A");
            await WaitUntilAsync(() => ReferenceEquals(host.Window.FocusManager?.GetFocusedElement(), second), what: "focus on the next question");

            var back = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Back");
            back.Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            await WaitUntilAsync(() => card.CurrentIndex == 0, what: "the previous question");
            host.Settle();
            await WaitUntilAsync(() => ReferenceEquals(host.Window.FocusManager?.GetFocusedElement(), Option(host, "X")), what: "focus on the previous question");
            await host.CloseAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Advancing_a_series_moves_focus_to_the_next_question() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            host.Permissions.Add(PermissionEntries.Question("q1",
                toolInputJson: """{"questions":[{"question":"Pick","options":[{"label":"A"},{"label":"B"}]},{"question":"Tags","multiSelect":true,"options":[{"label":"X"},{"label":"Y"}]}]}"""));
            host.Settle();
            var first = Option(host, "A");
            await WaitUntilAsync(() => ReferenceEquals(host.Window.FocusManager?.GetFocusedElement(), first), what: "the first option");

            Click(host, first);
            await WaitUntilAsync(() => ((QuestionCardViewModel)host.Chat.PendingCards.Single()).CurrentIndex == 1, what: "the next question");
            host.Settle();
            var next = Option(host, "X");
            await WaitUntilAsync(() => ReferenceEquals(host.Window.FocusManager?.GetFocusedElement(), next), what: "focus on the next question");
            await Assert.That(((QuestionOptionViewModel)next.DataContext!).IsSelected).IsFalse();
            await host.CloseAsync();
        });
    }

    /// A multi-select question toggles the selected class in place rather than advancing or submitting.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_picked_option_toggles_the_selected_class() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            host.Permissions.Add(PermissionEntries.Question("q1",
                toolInputJson: """{"questions":[{"question":"Tags","multiSelect":true,"options":[{"label":"X"},{"label":"Y"}]}]}"""));
            host.Settle();
            var option = Option(host, "X");
            await Assert.That(option.Classes.Contains("selected")).IsFalse();

            Click(host, option);
            await WaitUntilAsync(() => option.Classes.Contains("selected"), what: "the selected class");
            await Assert.That(Option(host, "Y").Classes.Contains("selected")).IsFalse();

            Click(host, option);
            await WaitUntilAsync(() => !option.Classes.Contains("selected"), what: "cleared");
            await host.CloseAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_series_renders_one_question_with_step_chips_and_ends_on_a_review() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            host.Permissions.Add(PermissionEntries.Question("q1",
                toolInputJson: """{"questions":[{"question":"Pick","header":"Choice","options":[{"label":"A"},{"label":"B"}]},{"question":"Tags","multiSelect":true,"options":[{"label":"X"},{"label":"Y"}]}]}"""));
            host.Settle();
            var card = (QuestionCardViewModel)host.Chat.PendingCards.Single();
            await Assert.That(Shows(host, "Pick")).IsTrue();
            await Assert.That(Shows(host, "Tags")).IsFalse();
            var chips = Steps(host);
            await Assert.That(chips.Select(c => ((QuestionStepViewModel)c.DataContext!).Title)).IsEquivalentTo(["Choice", "Question 2", "Review"], CollectionOrdering.Matching);
            await Assert.That(chips[0].Classes.Contains("current")).IsTrue();
            await Assert.That(host.View.GetVisualDescendants().OfType<Button>().Any(b => b.Content as string == "Submit" && b.IsEffectivelyVisible)).IsFalse();

            Click(host, Option(host, "A"));
            await WaitUntilAsync(() => card.CurrentIndex == 1, what: "advanced to the second question");
            host.Settle();
            await Assert.That(Shows(host, "Tags")).IsTrue();
            await Assert.That(Shows(host, "Pick")).IsFalse();
            chips = Steps(host);
            await Assert.That(chips[0].Classes.Contains("answered")).IsTrue();
            await Assert.That(chips[1].Classes.Contains("current")).IsTrue();

            Click(host, chips[2]);
            await WaitUntilAsync(() => card.IsOnReview, what: "the review step");
            host.Settle();
            await Assert.That(Shows(host, "Review your answers")).IsTrue();
            await Assert.That(Shows(host, "A")).IsTrue();
            await Assert.That(Shows(host, "Not answered")).IsTrue();
            var submit = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Submit");
            await Assert.That(submit.IsEffectivelyVisible).IsTrue();
            await Assert.That(submit.IsEffectivelyEnabled).IsFalse();
            await host.CloseAsync();
        });
    }

    /// A touch pan reaches the list as a scroll gesture, which routes on the bubbling strategy only;
    /// it must count as the reader's gesture like a wheel notch does, or every pan up is undone.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_scroll_gesture_up_leaves_the_reader_where_they_panned() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("pan.jsonl", Enumerable.Repeat(UserLine, 60).ToArray());
            await host.LoadAsync(path);
            await Assert.That(host.AtBottom()).IsTrue();

            var items = host.View.FindControl<ItemsControl>("ChatItems")!;
            var row = items.GetRealizedContainers().First();
            row.RaiseEvent(new ScrollGestureEventArgs(ScrollGestureEventArgs.GetNextFreeId(), new Vector(0, -300)) { RoutedEvent = InputElement.ScrollGestureEvent });
            host.Settle();
            var panned = host.Scroll.Offset.Y;
            await Assert.That(host.AtBottom()).IsFalse();

            await host.AppendAndTickAsync(path, 20);
            host.Settle();
            await Assert.That(host.Scroll.Offset.Y).IsEqualTo(panned);
            await host.CloseAsync();
        });
    }

    /// Pins the reader at the bottom across a question card's life. Marking the awaiting row
    /// changes its height, which makes the virtualizing panel drop its anchor and re-place every
    /// row from the average realized size; with tall prose above short rows that estimate is far
    /// off, so the extent collapses and the presenter clamps and anchor-shifts the offset. Neither
    /// move is the reader's, so the view must keep following through both the card's arrival and
    /// its retirement. The prose rows genuinely have to be tall — with uniform rows the estimate is
    /// exact and this test proves nothing.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_question_card_arriving_and_retiring_keeps_the_reader_at_the_bottom() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var prose = string.Join("\\n\\n", Enumerable.Range(1, 60).Select(i => $"Paragraph {i} of a long reply that wraps across the column."));
            var tall = "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"" + prose + "\"}]}}";
            const string question = """{"questions":[{"question":"Pick","options":[{"label":"A"},{"label":"B"}]}]}""";
            const string ask = $$$"""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"q-tool","name":"AskUserQuestion","input":{{{question}}}}]}}""";
            var path = Tmp.CreateFile("card.jsonl", [tall, tall, tall, .. Enumerable.Repeat(UserLine, 20), ask]);
            await host.LoadAsync(path);
            await Assert.That(host.AtBottom()).IsTrue();

            host.Permissions.Add(PermissionEntries.Entry("q1", "a1", "claude", ClaudeElicitation.ToolName, question, toolUseId: "q-tool"));
            await WaitUntilAsync(() => host.Chat.PendingCards.Count == 1, what: "the card");
            host.Settle();
            await Assert.That(host.AtBottom()).IsTrue();

            host.Permissions.Queue(PermissionResolveKind.Applied);
            var option = host.View.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("option"));
            // Headless pointer events do not focus, so the focus a real click gives the button is applied by hand.
            option.Focus(NavigationMethod.Pointer);
            Click(host, option);
            await WaitUntilAsync(() => host.Chat.PendingCards.Count == 0, what: "the card retired");
            host.Settle();
            host.Settle();

            await Assert.That(host.AtBottom()).IsTrue();
            await host.CloseAsync();
        });
    }

    /// Pins that a trailing group hidden behind a question card whose card has not arrived does not
    /// loop layout. A zero-height last row is re-estimated at the average row size on every pass,
    /// so the extent grows each pass, follow-tail chases it, and the render loop gives up with
    /// "Infinite layout loop detected". The rows above genuinely have to be uneven — with uniform
    /// rows the estimate is exact and this test proves nothing.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_question_waiting_for_its_card_does_not_loop_layout() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var prose = string.Join("\\n\\n", Enumerable.Range(1, 60).Select(i => $"Paragraph {i} of a long reply that wraps across the column."));
                var tall = "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"" + prose + "\"}]}}";
                const string question = """{"questions":[{"question":"Pick","options":[{"label":"A"},{"label":"B"}]}]}""";
                const string ask = $$$"""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"q-tool","name":"AskUserQuestion","input":{{{question}}}}]}}""";
                var path = Tmp.CreateFile("pending-question.jsonl",
                    [tall, tall, tall, UserLine, ThinkingLine, CallLine(1), ResultLine(1), UserLine, ThinkingLine, CallLine(2), ResultLine(2),
                     ThinkingLine, CallLine(3), ResultLine(3), CallLine(4), ResultLine(4), ask]);
                await host.LoadAsync(path);
                await Assert.That(host.Chat.Items[^1] is ToolGroupItem { SuppressedForPendingQuestion: true }).IsTrue();

                var extent = host.Scroll.Extent.Height;
                for (var i = 0; i < 5; i++) {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    Dispatcher.UIThread.RunJobs();
                }

                await Assert.That(host.Scroll.Extent.Height).IsEqualTo(extent);
                await Assert.That(host.AtBottom()).IsTrue();
            } finally {
                await host.CloseAsync();
            }
        });
    }

    /// Pins the reader at the bottom across a series answer, by click and by Enter. Either is an
    /// input inside the list, and the card swaps to the next question in the same layout pass; that
    /// growth is the card's, not the reader scrolling, so following has to carry on and land the
    /// whole next question in view. The next question genuinely has to be taller — a shorter one
    /// clamps back to the bottom on its own and this test proves nothing.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Answering_a_series_question_keeps_the_reader_at_the_bottom() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var prose = string.Join("\\n\\n", Enumerable.Range(1, 60).Select(i => $"Paragraph {i} of a long reply that wraps across the column."));
            var tall = "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"" + prose + "\"}]}}";
            var tags = string.Join(",", Enumerable.Range(1, 8).Select(i =>
                $$"""{"label":"Tag {{i}}","description":"A longer description of tag {{i}} that wraps across the column and adds height."}"""));
            var question = $$"""{"questions":[{"question":"Pick","options":[{"label":"A"},{"label":"B"}]},{"question":"Tags","multiSelect":true,"options":[{{tags}}]}]}""";
            var ask = $$$"""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"q-tool","name":"AskUserQuestion","input":{{{question}}}}]}}""";
            var path = Tmp.CreateFile("series.jsonl", [tall, tall, tall, .. Enumerable.Repeat(UserLine, 20), ask]);
            await host.LoadAsync(path);
            await Assert.That(host.AtBottom()).IsTrue();

            host.Permissions.Add(PermissionEntries.Entry("q1", "a1", "claude", ClaudeElicitation.ToolName, question, toolUseId: "q-tool"));
            await WaitUntilAsync(() => host.Chat.PendingCards.Count == 1, what: "the card");
            host.Settle();
            await Assert.That(host.AtBottom()).IsTrue();

            var card = (QuestionCardViewModel)host.Chat.PendingCards.Single();
            var option = Option(host, "A");
            // Headless pointer events do not focus, so the focus a real click gives the button is applied by hand.
            option.Focus(NavigationMethod.Pointer);
            Click(host, option);
            await WaitUntilAsync(() => card.CurrentIndex == 1, what: "the next question");
            host.Settle();
            host.Settle();
            await Assert.That(host.AtBottom()).IsTrue();

            var back = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Back");
            back.Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            await WaitUntilAsync(() => card.CurrentIndex == 0, what: "the first question again");
            host.Settle();
            Option(host, "A").Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            host.Press(PhysicalKey.Enter);
            await WaitUntilAsync(() => card.CurrentIndex == 1, what: "the next question by keyboard");
            host.Settle();
            host.Settle();

            await Assert.That(host.AtBottom()).IsTrue();
            await host.CloseAsync();
        });
    }

    /// Page Up from a focused option reaches the ScrollViewer, which pages the list: that is the
    /// reader's own move, so following stops where they paged instead of snapping back to the card.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Paging_up_from_a_focused_option_leaves_the_reader_where_they_paged() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("page.jsonl", Enumerable.Repeat(UserLine, 60).ToArray()));
            host.Permissions.Add(PermissionEntries.Question("q1"));
            await WaitUntilAsync(() => host.Chat.PendingCards.Count == 1, what: "the card");
            host.Settle();
            await Assert.That(host.AtBottom()).IsTrue();
            var start = host.Scroll.Offset.Y;

            Option(host, "A").Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            host.Press(PhysicalKey.PageUp);
            host.Settle();

            await Assert.That(host.AtBottom()).IsFalse();
            await Assert.That(host.Scroll.Offset.Y).IsLessThan(start - host.Scroll.Viewport.Height / 2);
            await host.CloseAsync();
        });
    }

    /// Page Up and Page Down typed in the composer page the transcript and leave focus in the
    /// composer; paging back down to the end resumes following.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Paging_from_the_composer_scrolls_the_transcript() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("page-composer.jsonl", Enumerable.Repeat(UserLine, 60).ToArray()));
            host.Settle();
            await Assert.That(host.AtBottom()).IsTrue();
            var start = host.Scroll.Offset.Y;

            host.Composer.Focus();
            Dispatcher.UIThread.RunJobs();
            host.Press(PhysicalKey.PageUp);
            host.Settle();
            host.Settle();

            await Assert.That(host.AtBottom()).IsFalse();
            await Assert.That(host.Scroll.Offset.Y).IsLessThan(start - host.Scroll.Viewport.Height / 2);
            await Assert.That(host.Composer.IsFocused).IsTrue();

            host.Press(PhysicalKey.PageDown);
            host.Settle();
            host.Settle();
            await Assert.That(host.AtBottom()).IsTrue();
            await host.CloseAsync();
        });
    }

    /// The chip strip's whole wiring: it is collapsed with an empty tray, a staged file renders a
    /// chip carrying its name and size, and the chip's own button takes that file back out.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Staged_chips_render_and_a_chip_removes_its_own_file() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.LoadAsync(Tmp.CreateFile("chips.jsonl", UserLine));
            var strip = host.View.FindControl<AttachmentChipStrip>("ChipStrip")!;
            await Assert.That(strip.IsVisible).IsFalse();

            host.Chat.Tray.AddAll([
                new StagedAttachment("a.png", "image/png", new byte[] { 1, 2, 3 }),
                new StagedAttachment("notes.txt", "text/plain", new byte[2048])]);
            host.Settle();

            await Assert.That(strip.IsVisible).IsTrue();
            await Assert.That(Chips(host).Select(c => c.FileName)).IsEquivalentTo(["a.png", "notes.txt"], CollectionOrdering.Matching);
            await Assert.That(Chips(host).Select(c => c.SizeLabel)).IsEquivalentTo(["3 B", "2 KB"], CollectionOrdering.Matching);

            var remove = strip.GetVisualDescendants().OfType<Button>().First(b => b.Name == "ChipRemove");
            Click(host, remove);

            await Assert.That(host.Chat.Tray.Items.Select(f => f.FileName)).IsEquivalentTo(["notes.txt"]);
            await Assert.That(Chips(host).Select(c => c.FileName)).IsEquivalentTo(["notes.txt"]);
            await host.CloseAsync();
        });
    }

    static List<StagedAttachmentViewModel> Chips(Host host) => host.View.GetVisualDescendants()
        .OfType<TextBlock>().Where(t => t.Name == "ChipName").Select(t => (StagedAttachmentViewModel)t.DataContext!).ToList();

    /// The hint the button carries exists only while the button is disabled, which is exactly when
    /// a tooltip is suppressed by default — and it arrives after the view is built, so the binding
    /// has to follow the channel rather than whatever the gate said at construction.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_attach_button_carries_its_hint_while_disabled() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.AttachAsync(Tmp.CreateFile("attach-hint.jsonl", UserLine));
            var button = host.View.FindControl<Button>("AttachButton")!;
            await Assert.That(ToolTip.GetShowOnDisabled(button)).IsTrue();

            host.Daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["input/2"]));
            host.Settle();
            await Assert.That(button.IsEnabled).IsFalse();
            await Assert.That(ToolTip.GetTip(button)).IsEqualTo("attachments aren't available for an in-place session");

            host.AllowAttachments();

            await Assert.That(button.IsEnabled).IsTrue();
            await Assert.That(ToolTip.GetTip(button)).IsNull();
            await host.CloseAsync();
        });
    }

    /// The view's half of the intake: a file dropped on the composer card reaches the tab's tray,
    /// and a text paste goes in through the TextBox exactly once.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_drop_on_the_composer_stages_the_file_and_a_text_paste_lands_once() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            await host.AttachAsync(Tmp.CreateFile("intake.jsonl", UserLine));
            host.AllowAttachments();
            await Assert.That(host.Chat.Attachments.CanAttach).IsTrue();

            var card = host.View.FindControl<Border>("ComposerCard")!;
            var transfer = new DataTransfer();
            var item = new DataTransferItem();
            item.SetFile(FakeStorageFile.Of("dropped.png", new byte[] { 1, 2, 3, 4 }));
            transfer.Add(item);

            card.RaiseEvent(new DragEventArgs(DragDrop.DragOverEvent, transfer, card, new Point(6, 6), KeyModifiers.None));
            host.Settle();
            await Assert.That(card.Classes.Contains("dragOver")).IsTrue();

            card.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, transfer, card, new Point(6, 6), KeyModifiers.None));
            await (host.View.PendingIntakeForTesting ?? Task.CompletedTask);
            host.Settle();

            await Assert.That(host.Chat.Tray.Items.Select(f => f.FileName)).IsEquivalentTo(["dropped.png"]);
            await Assert.That(card.Classes.Contains("dragOver")).IsFalse();

            await TopLevel.GetTopLevel(host.Composer)!.Clipboard!.SetDataAsync(new FakeAsyncDataTransfer(text: "pasted text"));
            host.Composer.Focus();
            Dispatcher.UIThread.RunJobs();
            host.Composer.RaiseEvent(new RoutedEventArgs(TextBox.PastingFromClipboardEvent));
            await (host.View.PendingIntakeForTesting ?? Task.CompletedTask);
            host.Settle();

            await Assert.That(host.Composer.Text).IsEqualTo("pasted text");
            await Assert.That(host.Chat.ComposerText).IsEqualTo("pasted text");
            await Assert.That(host.Chat.Tray.Count).IsEqualTo(1);
            await host.CloseAsync();
        });
    }

    static string ShellCall(string id, string input) =>
        $$$"""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"{{{id}}}","name":"Bash","input":{{{input}}}}]}}""";

    static string ShellLaunch(string id, string task) =>
        $$$"""{"type":"user","message":{"role":"user","content":[{"tool_use_id":"{{{id}}}","type":"tool_result","content":"Command running in background with ID: {{{task}}}.","is_error":false}]},"toolUseResult":{"stdout":"","stderr":"","interrupted":false,"isImage":false,"noOutputExpected":false,"backgroundTaskId":"{{{task}}}"}}""";

    static string ShellFinish(string id, string task) =>
        $$$"""{"type":"user","origin":{"kind":"task-notification"},"message":{"role":"user","content":"<task-notification>\n<task-id>{{{task}}}</task-id>\n<tool-use-id>{{{id}}}</tool-use-id>\n<status>completed</status>\n<summary>done</summary>\n</task-notification>"}}""";

    /// One banner above the queue holds every background task, folded to a count whose badge pulses
    /// behind the number; a click opens one row per task, each marked as a subagent or a command
    /// and only a subagent's row a button, and the banner goes once the last ends. A command with no description is named by its own text, shown once.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_background_tasks_banner_folds_to_a_count_and_a_click_opens_its_rows() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var banner = host.View.FindControl<Border>("BackgroundTasksBanner")!;
            var queued = host.View.FindControl<Border>("QueuedMessagesBanner")!;
            var note = host.View.FindControl<StackPanel>("ChatActivityBand")!;
            var composer = host.View.FindControl<Border>("ComposerCard")!;
            var band = host.View.FindControl<Border>("ComposerBand")!;
            foreach (Control part in new Control[] { banner, queued, note, composer })
                await Assert.That(part.GetVisualAncestors().Contains(band)).IsTrue().Because($"{part.Name} belongs in the composer band");
            await Assert.That(banner.IsVisible).IsFalse();
            await Assert.That(Grid.GetRow(banner)).IsLessThan(Grid.GetRow(queued));
            await Assert.That(Grid.GetRow(queued)).IsLessThan(Grid.GetRow(note));
            await Assert.That(Grid.GetRow(note)).IsLessThan(Grid.GetRow(composer));

            var path = Tmp.CreateFile("bg.jsonl", [
                AgentCallLine, AgentLaunchLine,
                ShellCall("toolu_S", """{"command":"dotnet test","description":"Run the full suite"}"""), ShellLaunch("toolu_S", "b1"),
                ShellCall("toolu_T", """{"command":"make check"}"""), ShellLaunch("toolu_T", "b2"),
            ]);
            await host.LoadAsync(path);
            await Assert.That(banner.IsVisible).IsTrue();
            var rows = host.View.FindControl<ScrollViewer>("BackgroundTasksScroll")!;
            await Assert.That(rows.IsVisible).IsFalse();
            var count = host.View.FindControl<Panel>("BackgroundTasksCount")!;
            await Assert.That(VisibleTexts(count)).IsEquivalentTo(new[] { "3" });
            var pulse = banner.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("toolRunning"));
            await Assert.That(pulse.GetVisualParent()).IsSameReferenceAs(count);
            await Assert.That(PulseClock.GetIsActive(pulse)).IsTrue();

            var toggle = host.View.FindControl<Button>("BackgroundTasksToggle")!;
            Click(host, toggle);
            var list = host.View.FindControl<ItemsControl>("BackgroundTasksList")!;
            await Assert.That(rows.IsVisible).IsTrue();
            await Assert.That(list.IsEffectivelyVisible).IsTrue();
            await Assert.That(AutomationProperties.GetName(toggle))
                .IsEqualTo("Background tasks, 1 subagent and 2 commands running, expanded");
            var shown = VisibleTexts(list);
            await Assert.That(shown).Contains("Explore");
            await Assert.That(shown).Contains("Map desktop chat UI surfaces");
            await Assert.That(shown).Contains("Run the full suite");
            await Assert.That(shown).Contains("dotnet test");
            await Assert.That(shown.Count(t => t.Contains("make check", StringComparison.Ordinal))).IsEqualTo(1);
            await Assert.That(shown.Any(t => t.StartsWith("running", StringComparison.Ordinal))).IsFalse();
            // Only the subagent opens a transcript, so only its row is a live button.
            var buttons = list.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "BackgroundTaskRow").Select(b => b.IsEnabled).ToList();
            await Assert.That(buttons).IsEquivalentTo(new[] { true, false, false }, CollectionOrdering.Matching);
            var kinds = list.GetVisualDescendants().OfType<AppIcon>().Where(i => i.IsEffectivelyVisible).Select(i => i.Kind ?? default).ToList();
            await Assert.That(kinds).IsEquivalentTo(new[] { ToolCategoryIcons.AgentIcon, ToolCategoryIcons.CommandIcon, ToolCategoryIcons.CommandIcon },
                CollectionOrdering.Matching);

            await host.AppendLinesAndTickAsync(path, AgentFinishLine, ShellFinish("toolu_S", "b1"), ShellFinish("toolu_T", "b2"));
            await Assert.That(banner.IsVisible).IsFalse();
            await host.CloseAsync();
        });
    }

    /// A command's name can run to 80 characters; on a narrow pane the name gives way, never the
    /// timer. 550 is the chat pane at the window's minimum width, beside the rail and the
    /// work-context pane.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(600, true)]
    [Arguments(550, true)]
    [Arguments(550, false)]
    public async Task A_long_command_name_never_pushes_the_timer_out_of_the_banner(double width, bool described) {
        await RunOnUiAsync(async () => {
            var host = new Host();
            host.Window.Width = width;
            const string text = "Run every integration suite against the staging server and collect the coverage";
            var input = described ? $$"""{"command":"make it","description":"{{text}}"}""" : $$"""{"command":"{{text}}"}""";
            await host.LoadAsync(Tmp.CreateFile("sh.jsonl", [ShellCall("toolu_S", input), ShellLaunch("toolu_S", "b1")]));
            Click(host, host.View.FindControl<Button>("BackgroundTasksToggle")!);

            var banner = host.View.FindControl<Border>("BackgroundTasksBanner")!;
            var row = host.Chat.Tasks.Rows.Single();
            var timer = banner.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.IsEffectivelyVisible && t.Text == row.ElapsedText);
            var right = timer.TranslatePoint(new Point(timer.Bounds.Width, 0), banner)!.Value.X;
            await Assert.That(right).IsLessThanOrEqualTo(banner.Bounds.Width);
            await Assert.That(timer.Bounds.Width).IsGreaterThan(0);
            await host.CloseAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_agent_task_card_opens_from_the_keyboard_and_goes_once_wrapped_up() {
        await RunOnUiAsync(async () => {
            var host = new Host();
            var path = Tmp.CreateFile("tasks.jsonl", [
                """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tl","name":"mcp__ccd_turn__update_plan","input":{"items":[{"content":"Read the logs","status":"in_progress"},{"content":"Report the cause","status":"pending"}]}}]}}""",
                """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"tl","content":"Plan shown (2 steps)."}]}}""",
            ]);
            await host.LoadAsync(path);
            var card = host.View.FindControl<Border>("AgentTasksCard")!;
            var toggle = host.View.FindControl<Button>("AgentTasksToggle")!;
            var scroll = host.View.FindControl<ScrollViewer>("AgentTasksScroll")!;
            await Assert.That(card.IsEffectivelyVisible).IsTrue();
            await Assert.That(VisibleTexts(card)).Contains("Tasks 0/2 · Read the logs");
            await Assert.That(scroll.IsVisible).IsFalse();

            toggle.Focus();
            host.Settle();
            host.Press(PhysicalKey.Enter);
            host.Settle();
            await Assert.That(VisibleTexts(scroll)).Contains("Report the cause");
            await Assert.That(AutomationProperties.GetName(toggle)).IsEqualTo("Tasks, 0 of 2 done, current: Read the logs, expanded");
            var states = scroll.GetVisualDescendants().OfType<Panel>().Select(p => AutomationProperties.GetName(p) ?? "").Where(n => n.Length > 0).ToList();
            await Assert.That(states).IsEquivalentTo(new[] { "In progress", "Pending" }, CollectionOrdering.Matching);

            toggle.Focus();
            host.Settle();
            host.Press(PhysicalKey.Tab);
            host.Settle();
            await Assert.That(scroll.IsFocused).IsTrue();
            await Assert.That(AutomationProperties.GetName(scroll)).IsEqualTo("Agent tasks");

            await host.AppendLinesAndTickAsync(path,
                """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tw","name":"mcp__ccd_turn__wrap_up","input":{"recap":"done"}}]}}""",
                """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"tw","content":"Shown."}]}}""");
            await Assert.That(card.IsVisible).IsFalse();
            await host.CloseAsync();
        });
    }

    /// The strip's toggle is a real button: the keyboard opens and folds the list, with no pointer involved.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_wake_up_toggle_folds_by_keyboard() {
        await RunOnUiAsync(async () => {
            using var directory = new FakeAgentDirectory();
            var source = new FakeWakeUpSource();
            var storeTime = new FakeTimeProvider();
            source.Answer(FakeWakeUpSource.Listing(("pending", storeTime.GetUtcNow() + TimeSpan.FromMinutes(5), "Read CI\nthen reviews")));
            using var store = new PendingWakeUps(directory, source, storeTime);
            directory.Rows.AddOrUpdate(AgentRow.FromLocal(Agent("a1", "claude", hasTerminal: true, sessionId: "s1"), new RepoIdentity("path:/repo", "repo")));
            var host = new Host(sessionId: Observable.Return<string?>("s1"), wakeUps: store);
            await WaitUntilAsync(() => host.Chat.WakeUps.HasRows, what: "the strip");
            host.Settle();
            var banner = host.View.FindControl<Border>("WakeUpsBanner")!;
            var toggle = host.View.FindControl<Button>("WakeUpsToggle")!;
            var scroll = host.View.FindControl<ScrollViewer>("WakeUpsScroll")!;
            await Assert.That(banner.IsVisible).IsTrue();
            await Assert.That(scroll.IsVisible).IsFalse();

            toggle.Focus();
            host.Settle();
            host.Press(PhysicalKey.Enter);
            host.Settle();
            await Assert.That(scroll.IsEffectivelyVisible).IsTrue();
            await Assert.That(VisibleTexts(scroll)).Contains("Read CI");
            await Assert.That(AutomationProperties.GetName(toggle)).EndsWith(", expanded");

            // A ReactiveCommand disables its button while it runs, and a disabled control drops keyboard focus.
            toggle.Focus();
            host.Settle();
            host.Press(PhysicalKey.Enter);
            host.Settle();
            await Assert.That(scroll.IsVisible).IsFalse();
            await host.CloseAsync();
        });
    }

    static List<string> VisibleTexts(Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToList();
}
