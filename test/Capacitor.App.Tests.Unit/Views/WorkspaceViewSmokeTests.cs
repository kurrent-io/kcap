using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;
using Capacitor.Cli.Core.LocalIpc;
using DynamicData;
using Microsoft.Extensions.Time.Testing;
using SvcSystems.UI.Terminal;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.Views;

/// Headless rendering acceptance for the session workspace: WorkspaceView is a UserControl, so
/// each test hosts it inside a plain Window purely to give headless something to Show(). This
/// VIEW is
/// normally handed its DataContext through MainWindow's ContentControl/DataTemplate swap
/// (WorkspaceNavigationTests exercises that path); a smoke test instead sets DataContext directly,
/// bypassing the template so the view under test is exactly WorkspaceView, not MainWindow's swap
/// machinery.
///
/// WorkspaceViewModel always builds a real TerminalTabViewModel internally, which reaches
/// Dispatcher.UIThread.InvokeAsync on every daemon-cache dto push regardless of has_terminal (both
/// the NoTerminal and the attach branches dispatch) -- so every test here runs through the same
/// RunOnUiAsync nesting WorkspaceViewModelTests/WorkspaceNavigationTests use (DispatchAsync for a
/// live pumped dispatcher, WithImmediateRxScheduler so ObserveOn(RxSchedulers.MainThreadScheduler)
/// applies synchronously) and carries [NotInParallel("AvaloniaSession")].
public class WorkspaceViewSmokeTests {
    const string AgentId = "0123456789abcdef0123456789abcdef";

    static AgentStatusDto Agent(string id, bool? hasTerminal, string vendor = "claude") =>
        WorkspaceFixtures.Agent(id, vendor, hasTerminal, "/repo/myproj");

    static (WorkspaceView View, WorkspaceViewModel Vm, FakeDaemonClientService Daemon, FakeTerminalAttachClientFactory Attach) Build(
            string agentId = AgentId, Func<ITerminalSurface>? surface = null, IPlanArtifactSource? planArtifacts = null) {
        var daemon = new FakeDaemonClientService();
        var attach = new FakeTerminalAttachClientFactory();
        var vm = new WorkspaceViewModel(
            agentId, daemon, NewActions(), attach.Factory, surface ?? (() => new FakeTerminalSurface()),
            new FakeTimeProvider(), new RecordingOpener(), new FakePermissionService(), new FakeWorkContextSource(),
            new ScriptedLocalControlOps(), new NoAttachmentUploader(), planArtifacts: planArtifacts);
        return (new WorkspaceView { DataContext = vm }, vm, daemon, attach);
    }

    static T? Find<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name);

    /// A shown workspace on a PTY session, laid out at a real pane size — the shape every
    /// tab/focus test below starts from.
    static async Task<(Window Window, WorkspaceViewModel Vm, FakeDaemonClientService Daemon, FakeTerminalAttachClientFactory Attach)> ShowPtyAsync(
            Func<ITerminalSurface>? surface = null) {
        var (view, vm, daemon, attach) = Build(surface: surface);
        var window = new Window { Content = view, Width = 900, Height = 600 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: true));
        await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return (window, vm, daemon, attach);
    }

    /// Nothing scrolls under the header on the Terminal tab, so Modern glass drops its blur there.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_header_blur_is_shown_over_chat_and_hidden_over_the_terminal() {
        await RunOnUiAsync(async () => {
            using var chrome = new DesktopModernChrome(Application.Current!, () => false);
            chrome.Apply(DesktopLookAndFeel.Modern, highContrast: false);
            var (window, vm, _, _) = await ShowPtyAsync();
            try {
                var blur = Find<Panel>(window, "HeaderOverlay")!.GetVisualChildren().OfType<BackdropBlur>().Single();
                await Assert.That(window.Classes.Contains(DesktopModernChrome.GlassClass)).IsTrue();
                await Assert.That(blur.IsEffectivelyVisible).IsTrue();

                await vm.ShowTerminalCommand.Execute();
                Dispatcher.UIThread.RunJobs();
                await Assert.That(blur.IsEffectivelyVisible).IsFalse();

                await vm.ShowChatCommand.Execute();
                Dispatcher.UIThread.RunJobs();
                await Assert.That(blur.IsEffectivelyVisible).IsTrue();
            } finally { window.Close(); await vm.TeardownAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Daemon_restart_replaces_empty_chat_hints_and_recovers_without_hiding_details() {
        await RunOnUiAsync(async () => {
            var (view, vm, daemon, _) = Build();
            var window = new Window { Content = view, Width = 1000, Height = 700 };
            try {
                window.Show();
                daemon.StatusSubject.OnNext(new(AttachState.Connected, null, null));
                daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: true));
                await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
                daemon.StatusSubject.OnNext(new(AttachState.Unreachable, ExpectedDaemonRestart.Reason, null));
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                await Assert.That(window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Reconnecting to session…")).IsTrue();
                await Assert.That(vm.Chat!.PhaseNote).IsEmpty();
                await Assert.That(vm.Chat.ShowsTerminalOffer).IsFalse();
                await Assert.That(Find<Control>(window, "WorkContextHost")!.IsEffectivelyVisible).IsTrue();
                if (Environment.GetEnvironmentVariable("KCAP_SHOTS_OUT") is { } dir) {
                    window.SetRenderScaling(2);
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    window.CaptureRenderedFrame()!.Save(Path.Join(dir, "daemon-restarting.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                }
                daemon.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                await Assert.That(window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "The daemon isn’t running")).IsTrue();
                _ = window.GetVisualDescendants().OfType<Button>().Single(b => b is { IsEffectivelyVisible: true, Content: "Start daemon" });
                await vm.StartDaemonCommand.Execute();
                await Assert.That(daemon.StartDaemonCallCount).IsEqualTo(1);
                daemon.StartBehavior = _ => Task.FromResult(new StartDaemonResult(false, "kcap CLI not found"));
                await vm.StartDaemonCommand.Execute();
                Dispatcher.UIThread.RunJobs();
                await Assert.That(vm.ConnectionNotice!.Title).IsEqualTo("The daemon didn’t start");
                await Assert.That(vm.ConnectionNotice.Detail).IsEqualTo("kcap CLI not found");
                daemon.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_incompatible", null));
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                await Assert.That(window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Couldn’t reconnect to this session")).IsTrue();
                await vm.RetryConnectionCommand.Execute();
                await Assert.That(daemon.RestartCount).IsEqualTo(1);
                if (Environment.GetEnvironmentVariable("KCAP_SHOTS_OUT") is { } failedDir) {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    window.CaptureRenderedFrame()!.Save(Path.Join(failedDir, "daemon-connection-failed.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                }
                daemon.StatusSubject.OnNext(new(AttachState.Connected, null, null));
                Dispatcher.UIThread.RunJobs();
                await Assert.That(vm.Chat.PhaseNote).IsNotEmpty();
                daemon.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));
                Dispatcher.UIThread.RunJobs();
                await Assert.That(vm.ConnectionNotice!.Title).IsEqualTo("The daemon isn’t running");
            } finally { window.Close(); await vm.TeardownAsync(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_idle_chat_resized_before_opening_terminal_uses_the_measured_terminal_size() {
        await RunOnUiAsync(async () => {
            var surface = new XtermTerminalSurface(80, 24);
            var (view, vm, daemon, attach) = Build(surface: () => surface);
            var window = new Window { Content = view, Width = 900, Height = 600 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: true) with { AwaitingInput = true });
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            var client = attach.Created.Single();
            await client.TriggerAttached("ready"u8.ToArray());
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var initialSize = surface.CurrentSize;

            window.Width = 1200;
            window.Height = 760;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(surface.CurrentSize).IsNotEqualTo(initialSize);
            await Assert.That(client.Resizes).IsEmpty();

            await vm.ShowTerminalCommand.Execute();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            await Assert.That(client.Resizes.Last()).IsEqualTo(surface.CurrentSize);
            await Assert.That(surface.Model.Terminal.Engine.GetLine(0)).IsEqualTo("ready");

            window.Width = 1000;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(client.Resizes.Last()).IsEqualTo(surface.CurrentSize);
            await vm.TeardownAsync();
            window.Close();
        });
    }

    /// Effectively visible under this window. A name that never gets realized into the visual
    /// tree — a collapsed surface's own controls — reads as not visible rather than throwing.
    static bool Visible(Window window, string name) => Find<Control>(window, name) is { IsEffectivelyVisible: true };

    static Control Banner(Window window) => Find<Control>(window, "ConnectionBanner")!;
    static T BannerPart<T>(Window window, string name) where T : Control =>
        Banner(window).GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    static bool IsOffscreen(Control control) =>
        Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(control).IsOffscreen();

    /// Everything a real Tab from `start` reaches, in order, until it comes back round. Avalonia's
    /// own navigation handler is internal, so the ring is walked by pressing the key.
    static List<IInputElement> TabRing(Window window, Control start) {
        start.Focus();
        Dispatcher.UIThread.RunJobs();
        var ring = new List<IInputElement>();
        var seen = new HashSet<IInputElement>();
        while (window.FocusManager?.GetFocusedElement() is { } current && seen.Add(current)) {
            ring.Add(current);
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
        }
        return ring;
    }

    /// Run-and-observe: drives ONE workspace through both has_terminal values for the same agent
    /// id. Chat is the default surface either way; the Chat/Terminal switch and the Terminal pane
    /// follow the PTY gate, and nothing stands in their place.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Chat_is_always_offered_and_the_terminal_pair_follows_ShowsTerminalTab() {
        await RunOnUiAsync(async () => {
            var (view, vm, daemon, _) = Build();
            var window = new Window { Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var chatButton = Find<Control>(window, "ChatTabButton")!;
            var chatHost = Find<Control>(window, "ChatHost")!;
            var tabButton = Find<Control>(window, "TerminalTabButton")!;
            var terminalHost = Find<Control>(window, "TerminalHost")!;

            daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: false));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            Dispatcher.UIThread.RunJobs();

            await Assert.That(vm.ShowsTerminalTab).IsFalse();
            await Assert.That(vm.ShowsSurfaceSwitch).IsFalse();
            await Assert.That(chatHost.IsVisible).IsTrue(); // Chat is the default surface
            await Assert.That(tabButton.IsEffectivelyVisible).IsFalse();
            await Assert.That(terminalHost.IsVisible).IsFalse();
            await Assert.That(Find<Control>(window, "NoTerminalNote")).IsNull();

            // Same agent id, has_terminal flips to true: WorkspaceViewModel's ShowsTerminalTab is a
            // plain Rx projection off the daemon cache (not gated by TerminalTabViewModel's own
            // one-shot resolve CAS), so a later update still moves it.
            daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: true));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            Dispatcher.UIThread.RunJobs();

            await Assert.That(vm.ShowsTerminalTab).IsTrue();
            await Assert.That(vm.ShowsSurfaceSwitch).IsTrue();
            await Assert.That(chatButton.IsEffectivelyVisible).IsTrue();
            await Assert.That(tabButton.IsEffectivelyVisible).IsTrue();
            await Assert.That(terminalHost.IsVisible).IsTrue();

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// A detached terminal renders in the session banner, with Reattach as its one action.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Detached_state_shows_the_reattach_banner() {
        await RunOnUiAsync(async () => {
            var (view, vm, daemon, attach) = Build();
            var window = new Window { Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: true));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await vm.ShowTerminalCommand.Execute();
            Dispatcher.UIThread.RunJobs();

            var client = attach.Created[^1];
            client.Result.SetResult(new AttachOutcome.Detached());
            await vm.Terminal.CurrentRunForTesting!;
            Dispatcher.UIThread.RunJobs();

            await Assert.That(vm.Terminal.State.Phase).IsEqualTo(TerminalSessionPhase.Detached);
            await Assert.That(Banner(window).IsEffectivelyVisible).IsTrue();
            await Assert.That(BannerPart<TextBlock>(window, "NoticeTitle").Text).IsEqualTo("Detached from the terminal");
            await Assert.That(BannerPart<Button>(window, "NoticeAction").Content).IsEqualTo("Reattach");

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Resolving_and_attaching_use_the_same_notice_then_an_attach_failure_offers_reattach() {
        await RunOnUiAsync(async () => {
            var (view, vm, daemon, attach) = Build();
            var window = new Window { Content = view, Width = 900, Height = 600 };
            try {
                window.Show();
                await vm.ShowTerminalCommand.Execute();
                Dispatcher.UIThread.RunJobs();

                var notice = Find<SessionConnectionNotice>(window, "TerminalNotice")!;
                var title = notice.FindControl<TextBlock>("SessionNoticeTitle")!;
                await Assert.That(vm.Terminal.State.Phase).IsEqualTo(TerminalSessionPhase.Resolving);
                await Assert.That(notice.IsEffectivelyVisible).IsTrue();
                await Assert.That(title.Text).IsEqualTo("Connecting to the terminal…");

                daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: true));
                await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
                Dispatcher.UIThread.RunJobs();

                await Assert.That(vm.Terminal.State.Phase).IsEqualTo(TerminalSessionPhase.Connecting);
                await Assert.That(title.Text).IsEqualTo("Connecting to the terminal…");
                var terminal = Find<Control>(window, "TerminalHost")!;
                await Assert.That(terminal.Opacity).IsEqualTo(0.0);
                await Assert.That(terminal.IsEnabled).IsFalse();

                attach.Created[^1].Result.SetResult(new AttachOutcome.Failed("The daemon couldn’t open the terminal."));
                await vm.Terminal.CurrentRunForTesting!;
                Dispatcher.UIThread.RunJobs();

                await Assert.That(notice.IsEffectivelyVisible).IsTrue();
                await Assert.That(title.Text).IsEqualTo("Terminal connection failed");
                await Assert.That(vm.TerminalPaneNotice!.Detail).IsEqualTo("Couldn’t connect to the session’s terminal. Try reattaching.");
                var reattach = notice.GetVisualDescendants().OfType<Button>()
                    .Single(b => Equals(b.Content, "Reattach") && b.IsEffectivelyVisible);
                await Assert.That(reattach.Command).IsSameReferenceAs(vm.Terminal.ReattachCommand);
                window.UpdateLayout();
                var point = CenterOf(reattach, window);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                await WaitUntilAsync(() => attach.Created.Count == 2, what: "the reattach client");
            } finally {
                window.Close();
                await vm.TeardownAsync();
            }
        });
    }

    /// A session no daemon restart resumed has no process, so its terminal has nothing to show: the
    /// notice takes the pane instead of sitting above a blank screen, and no banner repeats it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_session_not_resumed_shows_its_notice_in_place_of_the_terminal() {
        await RunOnUiAsync(async () => {
            var (view, vm, daemon, attach) = Build();
            var window = new Window { Content = view, Width = 900, Height = 600 };
            try {
                window.Show();
                await vm.ShowTerminalCommand.Execute();
                daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: true));
                await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
                attach.Created[^1].Result.SetResult(new AttachOutcome.Failed("The daemon couldn’t open the terminal."));
                await vm.Terminal.CurrentRunForTesting!;
                daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: true) with { Status = "Interrupted" });
                Dispatcher.UIThread.RunJobs();

                await Assert.That(vm.Terminal.State.Phase).IsEqualTo(TerminalSessionPhase.Interrupted);
                var notice = Find<SessionConnectionNotice>(window, "TerminalNotice")!;
                await Assert.That(notice.IsEffectivelyVisible).IsTrue();
                await Assert.That(notice.FindControl<TextBlock>("SessionNoticeTitle")!.Text).IsEqualTo("This session wasn’t resumed");
                await Assert.That(vm.HasBannerNotice).IsFalse();
                var terminal = Find<Control>(window, "TerminalHost")!;
                await Assert.That(terminal.IsEnabled).IsFalse();
                await Assert.That(terminal.IsHitTestVisible).IsFalse();
            } finally {
                window.Close();
                await vm.TeardownAsync();
            }
        });
    }

    /// Pins that a normal read-write attach shows NO banner — one would overlay the terminal
    /// content. Read-only keeps its banner because it is the only explanation for dead
    /// keystrokes.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Read_write_attached_state_shows_no_banner() {
        await RunOnUiAsync(async () => {
            var (view, vm, daemon, attach) = Build(surface: () => new XtermTerminalSurface(80, 24));
            var window = new Window { Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: true));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await vm.ShowTerminalCommand.Execute();
            Dispatcher.UIThread.RunJobs();

            var client = attach.Created[^1];
            await client.TriggerAttached([], reason: null);
            Dispatcher.UIThread.RunJobs();

            await Assert.That(vm.Terminal.State.Phase).IsEqualTo(TerminalSessionPhase.Attached);
            await Assert.That(vm.Terminal.State.ReadOnly).IsFalse();
            await Assert.That(Banner(window).IsEffectivelyVisible).IsFalse();
            await Assert.That(Find<SessionConnectionNotice>(window, "TerminalNotice")!.IsEffectivelyVisible).IsFalse();
            var terminal = Find<TerminalControl>(window, "TerminalHost")!;
            await Assert.That(terminal.Opacity).IsEqualTo(1.0);
            await Assert.That(terminal.IsFocused).IsTrue();

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// Companion to the read-write test above: a read-only attach (TriggerAttached with a reason) is
    /// the one attached mode with a banner, carrying the daemon's reason and Detach.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Read_only_attached_state_shows_the_warning_banner_and_detach_button() {
        await RunOnUiAsync(async () => {
            var (view, vm, daemon, attach) = Build();
            var window = new Window { Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: true));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await vm.ShowTerminalCommand.Execute();
            Dispatcher.UIThread.RunJobs();

            var client = attach.Created[^1];
            await client.TriggerAttached([], reason: "review");
            Dispatcher.UIThread.RunJobs();

            await Assert.That(vm.Terminal.State.Phase).IsEqualTo(TerminalSessionPhase.Attached);
            await Assert.That(vm.Terminal.State.ReadOnly).IsTrue();
            await Assert.That(BannerPart<TextBlock>(window, "NoticeTitle").Text).IsEqualTo("Read-only terminal");
            await Assert.That(vm.BannerNotice!.Detail).IsEqualTo("review");
            await Assert.That(BannerPart<Button>(window, "NoticeAction").IsEffectivelyVisible).IsTrue();
            await Assert.That(BannerPart<Button>(window, "NoticeAction").Content).IsEqualTo("Detach");

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// Pins the tab swap: Chat is the surface a PTY session opens on, and the terminal stays in
    /// the tree behind it — inert and reported offscreen, never unloaded.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Chat_opens_first_and_the_tabs_swap_the_surfaces_while_the_terminal_stays_in_the_tree() {
        await RunOnUiAsync(async () => {
            var (window, vm, _, attach) = await ShowPtyAsync();
            await attach.Created[^1].TriggerAttached([], reason: null);
            var chatHost = Find<Control>(window, "ChatHost")!;
            var banners = Banner(window);
            var terminalHost = Find<Control>(window, "TerminalHost")!;

            await Assert.That(vm.IsChatActive).IsTrue();
            await Assert.That(chatHost.IsEffectivelyVisible).IsTrue();
            await Assert.That(banners.IsEffectivelyVisible).IsFalse();
            await Assert.That(IsOffscreen(banners)).IsTrue();
            await Assert.That(terminalHost.IsEnabled).IsFalse();
            await Assert.That(terminalHost.IsHitTestVisible).IsFalse();
            await Assert.That(terminalHost.IsVisible).IsTrue();
            await Assert.That(terminalHost.Opacity).IsEqualTo(0.0);
            await Assert.That(IsOffscreen(terminalHost)).IsTrue();

            await vm.ShowTerminalCommand.Execute();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(chatHost.IsEffectivelyVisible).IsFalse();
            await Assert.That(IsOffscreen(chatHost)).IsTrue();
            await Assert.That(terminalHost.IsEnabled).IsTrue();
            await Assert.That(terminalHost.Opacity).IsEqualTo(1.0);
            await Assert.That(IsOffscreen(terminalHost)).IsFalse();
            await Assert.That(Find<Control>(window, "TerminalHost")).IsNotNull();

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// The limits stay in place whichever tab is open, and go once the session has ended.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_limits_bar_stays_across_tabs_until_the_session_ends() {
        await RunOnUiAsync(async () => {
            var (window, vm, daemon, attach) = await ShowPtyAsync();
            await attach.Created[^1].TriggerAttached([], reason: null);
            await Assert.That(Visible(window, "LimitsBar")).IsFalse();

            var agent = Agent(AgentId, hasTerminal: true) with { AccountDirectory = "/home/me/.claude-work", AccountId = "acc1", AccountLabel = "work" };
            daemon.Agents.AddOrUpdate(agent);
            Dispatcher.UIThread.RunJobs();
            await Assert.That(Visible(window, "LimitsBar")).IsTrue();

            await vm.ShowTerminalCommand.Execute();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(Visible(window, "LimitsBar")).IsTrue();

            daemon.Agents.AddOrUpdate(agent with { Status = "Completed" });
            Dispatcher.UIThread.RunJobs();
            await Assert.That(Visible(window, "LimitsBar")).IsFalse();

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// A session with no PTY gets the whole chat surface — host, composer and Send, focused as the
    /// active tab — and its own end is announced through the composer hint, not the terminal
    /// banner layer, which stays off the Chat tab entirely.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_session_without_a_terminal_shows_the_chat_surface_and_ends_in_the_composer() {
        await RunOnUiAsync(async () => {
            var (view, vm, daemon, _) = Build();
            var window = new Window { Content = view, Width = 900, Height = 600 };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: false));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var chatHost = Find<ChatTabView>(window, "ChatHost")!;
            await Assert.That(vm.IsChatActive).IsTrue();
            await Assert.That(chatHost.IsEffectivelyVisible).IsTrue();
            await Assert.That(Visible(window, "ComposerInput")).IsTrue();
            await Assert.That(Visible(window, "SendButton")).IsTrue();
            await Assert.That(chatHost.FindControl<TextBox>("ComposerInput")!.IsFocused).IsTrue();

            daemon.Agents.Remove(AgentId);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            await Assert.That(vm.Terminal.State.Phase).IsEqualTo(TerminalSessionPhase.SessionEnded);
            await Assert.That(Banner(window).IsEffectivelyVisible).IsFalse();
            await Assert.That(chatHost.IsEffectivelyVisible).IsTrue();
            await Assert.That(vm.Chat!.ComposerHint).IsEqualTo("This session has ended");

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// A launch the daemon has not published has no chat view model, and a chat surface bound to
    /// nothing draws every banner and the composer as empty shells: the starting panel stands
    /// alone until the first dto.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_starting_workspace_shows_the_starting_panel_and_no_chat_surface() {
        await RunOnUiAsync(async () => {
            var daemon = new FakeDaemonClientService();
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate(AgentRow.FromPending(
                new PendingLaunchDto(AgentId, "claude", "/repo/myproj", "Fix the flaky test", DateTime.UtcNow, "spawned"),
                new RepoIdentity("path:/repo/myproj", "myproj")));
            var vm = new WorkspaceViewModel(
                AgentId, daemon, NewActions(), new FakeTerminalAttachClientFactory().Factory, () => new FakeTerminalSurface(),
                new FakeTimeProvider(), new RecordingOpener(), new FakePermissionService(), new FakeWorkContextSource(),
                new ScriptedLocalControlOps(), new NoAttachmentUploader(), directory: directory);
            var window = new Window { Content = new WorkspaceView { DataContext = vm }, Width = 900, Height = 600 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var chatHost = Find<ChatTabView>(window, "ChatHost")!;
            await Assert.That(Visible(window, "StartingPanel")).IsTrue();
            await Assert.That(chatHost.IsVisible).IsFalse();
            await Assert.That(IsOffscreen(chatHost)).IsTrue();
            await Assert.That(Visible(window, "OpenInWebButton")).IsFalse();
            await Assert.That(Visible(window, "StopButton")).IsTrue().Because("a starting launch can be cancelled");
            foreach (var name in new[] { "ChatActivityNote", "BackgroundTasksBanner", "QueuedMessagesBanner", "ComposerCard", "ReadOnlyBanner", "SendButton" })
                await Assert.That(Visible(window, name)).IsFalse().Because($"{name} has nothing to show yet");

            daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: false));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            await Assert.That(Visible(window, "StartingPanel")).IsFalse();
            await Assert.That(Visible(window, "OpenInWebButton")).IsTrue();
            await Assert.That(Visible(window, "StopButton")).IsTrue();
            await Assert.That(chatHost.IsEffectivelyVisible).IsTrue();
            await Assert.That(Visible(window, "ComposerInput")).IsTrue();
            await Assert.That(Visible(window, "BackgroundTasksBanner")).IsFalse();

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// Pins why the off-tab terminal is faded rather than collapsed: the PTY is sized from the
    /// laid-out pane, so opening on Chat must not hand the daemon the surface's ctor default.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_workspace_opened_on_chat_still_reports_the_laid_out_pane_size() {
        await RunOnUiAsync(async () => {
            XtermTerminalSurface? surface = null;
            var (window, vm, _, attach) = await ShowPtyAsync(surface: () => surface = new XtermTerminalSurface(80, 24));
            var client = attach.Created[^1];

            await Assert.That((client.Cols, client.Rows)).IsNotEqualTo((80, 24));
            await Assert.That((client.Cols, client.Rows)).IsEqualTo(surface!.CurrentSize);

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// Pins that focus follows the active tab, and that a terminal going live under the Chat tab
    /// does not steal the composer's focus when either the surface or the acknowledgement arrives.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Focus_follows_the_tab_and_survives_a_late_model_assignment() {
        await RunOnUiAsync(async () => {
            var (window, vm, _, attach) = await ShowPtyAsync();
            var composer = Find<TextBox>(window, "ComposerInput")!;
            var terminalHost = Find<TerminalControl>(window, "TerminalHost")!;
            await Assert.That(composer.IsFocused).IsTrue();

            terminalHost.Model = new XtermTerminalSurface(80, 24).Model;
            Dispatcher.UIThread.RunJobs();
            await Assert.That(terminalHost.IsFocused).IsFalse();
            await Assert.That(composer.IsFocused).IsTrue();

            await attach.Created.Single().TriggerAttached([]);
            Dispatcher.UIThread.RunJobs();
            await Assert.That(composer.IsFocused).IsTrue();

            await vm.ShowTerminalCommand.Execute();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(terminalHost.IsFocused).IsTrue();

            await vm.ShowChatCommand.Execute();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(composer.IsFocused).IsTrue();

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// Pins that the inactive surface is out of the keyboard's reach in both directions — a Tab
    /// from either tab's own controls never lands on the other's.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Tab_traversal_never_reaches_the_inactive_surface() {
        await RunOnUiAsync(async () => {
            var (window, vm, _, attach) = await ShowPtyAsync();
            attach.Created[^1].Result.SetResult(new AttachOutcome.Detached());
            await vm.Terminal.CurrentRunForTesting!;
            Dispatcher.UIThread.RunJobs();

            var composer = Find<TextBox>(window, "ComposerInput")!;
            var banner = Banner(window);
            var send = Find<Control>(window, "SendButton")!;
            var terminalHost = Find<Control>(window, "TerminalHost")!;

            var ringFromComposer = TabRing(window, composer);
            await Assert.That(ringFromComposer).Contains(composer);
            await Assert.That(ringFromComposer.Any(c => c is Visual v && (v == banner || v.GetVisualAncestors().Contains(banner)))).IsFalse();

            await vm.ShowTerminalCommand.Execute();
            Dispatcher.UIThread.RunJobs();
            var ringFromTerminal = TabRing(window, terminalHost);
            await Assert.That(ringFromTerminal).Contains(terminalHost);
            await Assert.That(ringFromTerminal).DoesNotContain(composer);
            await Assert.That(ringFromTerminal).DoesNotContain(send);

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// The header mark is the session status: a word, the same sentence for the screen reader
    /// and the tooltip's first line, and the extra fact only on hover.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Header_status_names_working_idle_and_needs_you() {
        await RunOnUiAsync(async () => {
            var (window, vm, daemon, _) = await ShowPtyAsync();
            try {
                daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: true) with { AwaitingInput = false });
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var working = StatusMark(window);
                await Assert.That(working.IsEffectivelyVisible).IsTrue();
                var workingWord = working.FindControl<TextBlock>("StatusWord")!;
                await Assert.That(workingWord.Text).IsEqualTo("Working");
                var peer = ControlAutomationPeer.CreatePeerForElement(workingWord);
                var changes = new List<string?>();
                peer.PropertyChanged += (_, e) => {
                    if (e.Property == AutomationElementIdentifiers.NameProperty && peer.GetLiveSetting() == AutomationLiveSetting.Polite)
                        changes.Add(e.NewValue as string);
                };
                var workingLines = TipLines(working);
                await Assert.That(workingLines[0]).StartsWith("Working for ");
                await Assert.That(AutomationProperties.GetName(working)).IsEqualTo(workingLines[0]);
                await Assert.That(Visible(window, "ChatActivityNote")).IsFalse();

                daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: true) with { AwaitingInput = true });
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                await AssertStatus(window, "Idle", "Idle");

                var limit = new UsageLimitNoticeDto(
                    UsageLimitKinds.Blocked, "Weekly limit reached", "Pick one", [new UsageLimitOptionDto(1, "Stop")]);
                daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: true) with { AwaitingInput = false, UsageLimit = limit });
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                await AssertStatus(window, "Needs you", "Needs you");
                await Assert.That(changes).IsEquivalentTo(new string?[] { "Idle", "Needs you" });
                var needsYou = string.Join('\n', TipLines(StatusMark(window)));
                await Assert.That(needsYou).Contains("Weekly limit reached");
                await Assert.That(needsYou).Contains("Usage limit");
            } finally {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                await vm.TeardownAsync();
            }
        });
    }

    static AgentStatusMark StatusMark(Window window) =>
        window.GetVisualDescendants().OfType<AgentStatusMark>().Single(mark => mark.Name == "WorkspaceStatus");

    static async Task AssertStatus(Window window, string word, string accessibleName) {
        var mark = StatusMark(window);
        await Assert.That(mark.IsEffectivelyVisible).IsTrue();
        var text = mark.FindControl<TextBlock>("StatusWord")!;
        await Assert.That(text.Text).IsEqualTo(word);
        await Assert.That(AutomationProperties.GetName(mark)).IsEqualTo(accessibleName);
        await Assert.That(TipLines(mark)[0]).IsEqualTo(accessibleName);
    }

    static string[] TipLines(Control control) {
        ToolTip.SetIsOpen(control, true);
        Dispatcher.UIThread.RunJobs();
        var tip = (Control)ToolTip.GetTip(control)!;
        tip.UpdateLayout();
        var lines = tip.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsVisible)
            .Select(t => t.Text ?? "")
            .ToArray();
        ToolTip.SetIsOpen(control, false);
        return lines;
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_artefacts_position_shows_with_a_document_and_hosts_the_list_and_reader() {
        await RunOnUiAsync(async () => {
            var source = new FakePlanArtifactSource();
            source.Enqueue(Ready(Doc("docs/x-design.md") with { Source = "discovered" }));
            var (view, vm, daemon, _) = Build(planArtifacts: source);
            var window = new Window { Content = view, Width = 1000, Height = 640 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(Find<Button>(window, "ArtefactsTabButton")!.IsEffectivelyVisible).IsFalse();

            daemon.Agents.AddOrUpdate(WorkspaceFixtures.Agent(AgentId, "claude", hasTerminal: true, repoPath: "/repo/myproj", sessionId: AgentId));
            await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
            await (vm.Artefacts.PendingReadForTesting ?? Task.CompletedTask);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            await Assert.That(Find<Button>(window, "ArtefactsTabButton")!.IsEffectivelyVisible).IsTrue();
            await Assert.That(Find<ContentControl>(window, "ArtefactsHost")!.Content).IsNull();

            await vm.ShowArtefactsCommand.Execute();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            await Assert.That(Find<ContentControl>(window, "ArtefactsHost")!.Content).IsTypeOf<ArtefactsView>();
            await Assert.That(Find<Border>(window, "SelectorBar")!.IsEffectivelyVisible).IsTrue();
            await Assert.That(Find<ContentControl>(window, "DocumentReaderHost")!.IsEffectivelyVisible).IsTrue();

            await vm.Artefacts.SelectCommand.Execute(vm.Artefacts.Documents[0]);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var docPath = Find<TextBlock>(window, "DocumentPath")!;
            var docKind = Find<TextBlock>(window, "DocumentKind")!;
            var docMeta = Find<TextBlock>(window, "DocumentMeta")!;
            await Assert.That(docPath.Text).IsEqualTo("docs/x-design.md");
            await Assert.That(docKind.Text).IsEqualTo("Design");
            await Assert.That(docKind.TranslatePoint(default, window)!.Value.X)
                .IsGreaterThan(docPath.TranslatePoint(default, window)!.Value.X);
            await Assert.That(docMeta.TranslatePoint(default, window)!.Value.Y)
                .IsEqualTo(docPath.TranslatePoint(default, window)!.Value.Y).Within(2.0);
            await Assert.That(Find<ScrollViewer>(window, "DocumentScroll")!.IsEffectivelyVisible).IsTrue();
            await Assert.That(Find<Border>(window, "DocumentNotice")!.IsEffectivelyVisible).IsFalse();

            window.Close();
            await vm.TeardownAsync();
        });
    }

    /// The header toggle waits for a graded reply in the chat on screen, then a click flips the shared
    /// basis between faded and normal; another tab hides it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_progressive_disclosure_toggle_shows_for_a_graded_chat_and_flips_the_fade() {
        await RunOnUiAsync(async () => {
            var basis = ProgressiveDisclosureViewModel.Shared;
            var was = basis.Enabled;
            using var tmp = new TempDir();
            var (window, vm, daemon, _) = await ShowPtyAsync();
            try {
                await Assert.That(Visible(window, "ProgressiveDisclosureButton")).IsFalse();

                var path = tmp.CreateFile("graded.jsonl", [
                    """{"type":"assistant","message":{"content":[{"type":"text","text":"Done. ⌞It took a while.⌟"}]}}"""]);
                daemon.Agents.AddOrUpdate(Agent(AgentId, hasTerminal: true) with { TranscriptPath = path });
                await (vm.Chat!.PendingReadForTesting ?? Task.CompletedTask);
                Dispatcher.UIThread.RunJobs();
                await Assert.That(vm.Chat.HasProgressiveDisclosureMarks).IsTrue();
                var button = Find<Button>(window, "ProgressiveDisclosureButton")!;
                await Assert.That(button.IsEffectivelyVisible).IsTrue();
                await Assert.That(ToolTip.GetTip(button)).IsEqualTo("Progressive disclosure");

                basis.Enabled = true;
                button.Command!.Execute(null);
                Dispatcher.UIThread.RunJobs();
                await Assert.That(basis.Enabled).IsFalse();
                await Assert.That(button.Classes.Contains("on")).IsFalse();

                vm.ShowTerminalCommand.Execute().Subscribe();
                Dispatcher.UIThread.RunJobs();
                await Assert.That(button.IsEffectivelyVisible).IsFalse();
            } finally {
                basis.Enabled = was;
                window.Close();
                await vm.TeardownAsync();
            }
        });
    }

    /// The header's right side is icons: the segment is what grows.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Open_in_web_names_itself_in_a_tooltip() {
        await RunOnUiAsync(async () => {
            var (window, vm, _, _) = await ShowPtyAsync();
            var button = Find<Button>(window, "OpenInWebButton")!;
            await Assert.That(button.Content).IsNotTypeOf<string>();
            await Assert.That(ToolTip.GetTip(button)).IsEqualTo("Open in web");
            window.Close();
            await vm.TeardownAsync();
        });
    }

    /// A workspace the app may rename: the daemon advertises rename, shares the app's server and
    /// account, and the agent is public with a session.
    static async Task<(Window Window, WorkspaceViewModel Vm, ScriptedLocalControlOps Ops)> ShowRenamableAsync(
            FakeTerminalAttachClientFactory? attach = null) {
        var daemon = new FakeDaemonClientService();
        var ops = new ScriptedLocalControlOps();
        daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, [RenameWire.Capability]));
        var snap = FakeDaemonClientService.Snap();
        daemon.SnapshotsSubject.OnNext(snap with { Daemon = snap.Daemon with { UserSubject = "u1" } });
        var vm = new WorkspaceViewModel(
            AgentId, daemon, NewActions(), (attach ?? new FakeTerminalAttachClientFactory()).Factory,
            () => attach is null ? new FakeTerminalSurface() : new XtermTerminalSurface(80, 24),
            new FakeTimeProvider(), new RecordingOpener(), new FakePermissionService(), new FakeWorkContextSource(),
            ops, new NoAttachmentUploader(), localDaemonOnAppServer: new BehaviorSubject<bool>(true),
            appSubject: new BehaviorSubject<string?>("u1"), notifier: new RecordingNotifier());
        var window = new Window { Content = new WorkspaceView { DataContext = vm }, Width = 900, Height = 600 };
        window.Show();
        daemon.Agents.AddOrUpdate(WorkspaceFixtures.Agent(AgentId, "claude", hasTerminal: attach is not null, "/repo/myproj",
            sessionId: "s1", isPrivate: false) with { Title = "Old name" });
        await (vm.Terminal.PendingResolveWorkForTesting ?? Task.CompletedTask);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return (window, vm, ops);
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_local_attach_keeps_focus_in_the_title_editor() {
        await RunOnUiAsync(async () => {
            var attach = new FakeTerminalAttachClientFactory();
            var (window, vm, _) = await ShowRenamableAsync(attach);
            try {
                await vm.ShowTerminalCommand.Execute();
                Dispatcher.UIThread.RunJobs();
                await vm.TitleEditor.BeginEditCommand.Execute();
                Dispatcher.UIThread.RunJobs();
                var input = Find<TextBox>(window, "TitleInput")!;
                await Assert.That(input.IsFocused).IsTrue();

                await attach.Created.Single().TriggerAttached([]);
                Dispatcher.UIThread.RunJobs();

                await Assert.That(vm.Terminal.State.Phase).IsEqualTo(TerminalSessionPhase.Attached);
                await Assert.That(input.IsFocused).IsTrue();
            } finally {
                window.Close();
                await vm.TeardownAsync();
            }
        });
    }

    static Point CenterOf(Control control, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    /// Tab reaches the title, Enter opens the field with the whole title selected, Enter saves through the
    /// daemon, and focus lands back on the title showing the new name. There is no separate rename button.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_keyboard_renames_from_the_title_and_returns_to_it() {
        await RunOnUiAsync(async () => {
            var (window, vm, ops) = await ShowRenamableAsync();
            ops.Rename = _ => Task.FromResult(new SessionRenameAckDto(true, null, "New name"));

            var title = Find<TextBlock>(window, "TitleText")!;
            await Assert.That(Find<Button>(window, "RenameButton")).IsNull();
            await Assert.That(Visible(window, "TitleInput")).IsFalse();
            await Assert.That(title.Text).IsEqualTo("Old name");
            await Assert.That(AutomationProperties.GetHelpText(title)).IsEqualTo(SessionTitleEditor.RenameHelp);

            await Assert.That(title.Focus(NavigationMethod.Tab)).IsTrue();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var input = Find<TextBox>(window, "TitleInput")!;
            await Assert.That(input.IsEffectivelyVisible).IsTrue();
            await Assert.That(input.IsFocused).IsTrue();
            await Assert.That(input.SelectedText).IsEqualTo("Old name");
            await Assert.That(title.IsEffectivelyVisible).IsFalse();
            await Assert.That(Visible(window, "SaveRenameButton")).IsTrue();
            await Assert.That(Visible(window, "CancelRenameButton")).IsTrue();

            input.Text = "New name";
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await WaitUntilAsync(() => { Dispatcher.UIThread.RunJobs(); return !vm.TitleEditor.IsEditing; }, what: "saved");
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            await Assert.That(ops.RenamePayloads.Select(r => r.Title)).IsEquivalentTo(new[] { "New name" });
            await Assert.That(title.Text).IsEqualTo("New name");
            await Assert.That(title.IsFocused).IsTrue();

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// Escape from a keyboard rename puts focus back on the title, where Tab found it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Escape_returns_focus_to_the_title() {
        await RunOnUiAsync(async () => {
            var (window, vm, _) = await ShowRenamableAsync();
            var title = Find<TextBlock>(window, "TitleText")!;
            title.Focus(NavigationMethod.Tab);
            window.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(Find<TextBox>(window, "TitleInput")!.IsFocused).IsTrue();

            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            await Assert.That(vm.TitleEditor.IsEditing).IsFalse();
            await Assert.That(title.IsFocused).IsTrue();

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// A click on the title itself opens the field with the whole title selected.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Clicking_the_title_opens_the_editor() {
        await RunOnUiAsync(async () => {
            var (window, vm, _) = await ShowRenamableAsync();
            var title = Find<TextBlock>(window, "TitleText")!;

            window.MouseDown(CenterOf(title, window), MouseButton.Left);
            window.MouseUp(CenterOf(title, window), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var input = Find<TextBox>(window, "TitleInput")!;
            await Assert.That(input.IsEffectivelyVisible).IsTrue();
            await Assert.That(input.IsFocused).IsTrue();
            await Assert.That(input.SelectedText).IsEqualTo("Old name");

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// A screen reader's Invoke on the title opens the field focused, as a click does.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Invoking_the_title_from_assistive_technology_opens_the_editor() {
        await RunOnUiAsync(async () => {
            var (window, vm, _) = await ShowRenamableAsync();
            var title = Find<TextBlock>(window, "TitleText")!;
            var invoke = ControlAutomationPeer.CreatePeerForElement(title).GetProvider<IInvokeProvider>();
            await Assert.That(invoke).IsNotNull();

            invoke!.Invoke();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            await Assert.That(vm.TitleEditor.IsEditing).IsTrue();
            await Assert.That(Find<TextBox>(window, "TitleInput")!.IsFocused).IsTrue();

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// A right click on the title leaves it read-only.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_right_click_on_the_title_does_not_open_the_editor() {
        await RunOnUiAsync(async () => {
            var (window, vm, _) = await ShowRenamableAsync();
            var title = Find<TextBlock>(window, "TitleText")!;

            window.MouseDown(CenterOf(title, window), MouseButton.Right);
            window.MouseUp(CenterOf(title, window), MouseButton.Right);
            Dispatcher.UIThread.RunJobs();

            await Assert.That(vm.TitleEditor.IsEditing).IsFalse();

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// Escape leaves the field without a call, and the title is what it was.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Escape_closes_the_editor_without_renaming() {
        await RunOnUiAsync(async () => {
            var (window, vm, ops) = await ShowRenamableAsync();
            await vm.TitleEditor.BeginEditCommand.Execute();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var input = Find<TextBox>(window, "TitleInput")!;
            input.Text = "Half typed";
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            await Assert.That(vm.TitleEditor.IsEditing).IsFalse();
            await Assert.That(ops.RenamePayloads).IsEmpty();
            await Assert.That(Find<TextBlock>(window, "TitleText")!.Text).IsEqualTo("Old name");

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }

    /// The header drags the window from a blank press; a press inside the field or on its buttons
    /// must never reach that handler.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Pressing_inside_the_editor_never_reaches_the_header_drag() {
        await RunOnUiAsync(async () => {
            var (window, vm, _) = await ShowRenamableAsync();
            var reached = new List<string>();
            var view = (WorkspaceView)window.Content!;
            view.AddHandler(InputElement.PointerPressedEvent, (_, e) => reached.Add((e.Source as Control)?.Name ?? "?"));

            // The probe is live: a press on blank header space is a header press.
            var header = Find<Border>(window, "SessionHeader")!;
            var blank = header.TranslatePoint(new Point(header.Bounds.Width / 2, 4), window)!.Value;
            window.MouseDown(blank, MouseButton.Left);
            window.MouseUp(blank, MouseButton.Left);
            await Assert.That(reached).IsNotEmpty();
            reached.Clear();

            var title = Find<TextBlock>(window, "TitleText")!;
            window.MouseDown(CenterOf(title, window), MouseButton.Left);
            window.MouseUp(CenterOf(title, window), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Assert.That(vm.TitleEditor.IsEditing).IsTrue();

            foreach (var name in new[] { "TitleInput", "CancelRenameButton" }) {
                var target = Find<Control>(window, name)!;
                window.MouseDown(CenterOf(target, window), MouseButton.Left);
                window.MouseUp(CenterOf(target, window), MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }

            await Assert.That(reached).IsEmpty();

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await vm.TeardownAsync();
        });
    }
}
