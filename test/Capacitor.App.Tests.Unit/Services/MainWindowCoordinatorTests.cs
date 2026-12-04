using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Capacitor.App.Services;
using Capacitor.App.Views;
using TUnit.Assertions.Enums;
using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.App.Tests.Unit.Services;

public class MainWindowCoordinatorTests {
    /// Automatic handover must not reveal the new main window while the predecessor is still quitting.
    [Test]
    public async Task Automatic_update_handover_waits_for_earlier_instances_to_finish() {
        var earlier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = false;
        var completion = App.CompleteUpdateAsync(earlier.Task, () => opened = true);

        await Assert.That(opened).IsFalse();
        earlier.SetResult();
        await completion;
        await Assert.That(opened).IsTrue();
    }

    /// A held launch never builds the main window: the factory would throw here.
    [Test]
    public async Task A_held_launch_raises_its_own_window_for_every_request_to_show_the_main_one() {
        var raised = 0;
        var coordinator = new MainWindowCoordinator(() => throw new InvalidOperationException("built the main window")) {
            ShowInstead = () => raised++,
        };

        coordinator.ShowMainWindow(AppOpenEntry.Other);
        App.MainWindowAction(coordinator, AppOpenEntry.Other)?.Invoke();

        await Assert.That(raised).IsEqualTo(2);
        await Assert.That(coordinator.Window).IsNull();
    }

    /// Each trip loses the maximized state while the window is hidden, as Win32 does for a maximize
    /// the OS performed and an X11 window manager does on unmap; each must still come back maximized.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_maximized_window_comes_back_maximized_from_every_trip_to_the_tray() {
        var states = await AvaloniaSession.DispatchAsync(() => {
            var coordinator = Shown();
            var window = coordinator.Window!;
            window.WindowState = WindowState.Maximized;
            var seen = new List<WindowState>();
            for (var trip = 0; trip < 3; trip++) {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                window.WindowState = WindowState.Normal;
                coordinator.ShowMainWindow(AppOpenEntry.Other);
                Dispatcher.UIThread.RunJobs();
                seen.Add(window.WindowState);
            }
            Quit(coordinator);
            return seen;
        });

        await Assert.That(states).IsEquivalentTo(
            [WindowState.Maximized, WindowState.Maximized, WindowState.Maximized], CollectionOrdering.Matching);
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_window_closed_to_the_tray_while_minimized_comes_back_as_it_was_before() {
        var state = await AvaloniaSession.DispatchAsync(() => {
            var coordinator = Shown();
            var window = coordinator.Window!;
            window.WindowState = WindowState.Maximized;
            window.WindowState = WindowState.Minimized;
            window.Close();
            Dispatcher.UIThread.RunJobs();
            coordinator.ShowMainWindow(AppOpenEntry.Other);
            Dispatcher.UIThread.RunJobs();
            var result = window.WindowState;
            Quit(coordinator);
            return result;
        });

        await Assert.That(state).IsEqualTo(WindowState.Maximized);
    }

    /// The headless screen is 1920x1280: a frame left past its edge is pulled fully back onto it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_normal_window_off_the_screen_comes_back_inside_its_work_area() {
        var (position, width, state) = await AvaloniaSession.DispatchAsync(() => {
            var coordinator = Shown();
            var window = coordinator.Window!;
            window.Width = 1400;
            window.Height = 760;
            window.Position = new PixelPoint(5000, 5000);
            window.Close();
            Dispatcher.UIThread.RunJobs();
            coordinator.ShowMainWindow(AppOpenEntry.Other);
            Dispatcher.UIThread.RunJobs();
            var result = (window.Position, window.Width, window.WindowState);
            Quit(coordinator);
            return result;
        });

        await Assert.That(position).IsEqualTo(new PixelPoint(520, 520));
        await Assert.That(width).IsEqualTo(1400d);
        await Assert.That(state).IsEqualTo(WindowState.Normal);
    }

    /// A notification opening a session navigates before the window reappears, so what the hide
    /// parked is not rebuilt first only to be replaced.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Navigating_while_showing_runs_before_the_parked_workspace_is_restored() {
        var order = await AvaloniaSession.DispatchAsync(() => {
            var calls = new List<string>();
            var coordinator = new MainWindowCoordinator(
                () => {
                    var window = new MainWindow();
                    window.Show();
                    return window;
                },
                parkWorkspace: _ => calls.Add("park"),
                restoreWorkspace: _ => calls.Add("restore"));
            coordinator.ShowMainWindow(AppOpenEntry.Other);
            coordinator.Window!.Close();
            Dispatcher.UIThread.RunJobs();
            coordinator.ShowMainWindow(AppOpenEntry.Other, window => calls.Add(window.IsVisible ? "navigate shown" : "navigate hidden"));
            Dispatcher.UIThread.RunJobs();
            Quit(coordinator);
            return calls;
        });

        await Assert.That(order).IsEquivalentTo(["park", "navigate hidden", "restore"], CollectionOrdering.Matching);
    }

    /// A user's close hides the window and says so; a quit's close is a real close and says nothing.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_user_close_reports_the_hide_and_a_quit_does_not() {
        var (afterClose, afterShow, afterQuit) = await AvaloniaSession.DispatchAsync(() => {
            int hidden = 0, shown = 0;
            var coordinator = new MainWindowCoordinator(
                () => {
                    var window = new MainWindow();
                    window.Show();
                    return window;
                },
                onHidden: () => hidden++, onShown: () => shown++);
            coordinator.ShowMainWindow(AppOpenEntry.Other);
            coordinator.Window!.Close();
            Dispatcher.UIThread.RunJobs();
            var closed = (hidden, coordinator.Window?.IsVisible);
            coordinator.ShowMainWindow(AppOpenEntry.Other);
            Dispatcher.UIThread.RunJobs();
            var reshown = shown;
            Quit(coordinator);
            return (closed, reshown, hidden);
        });

        await Assert.That(afterClose).IsEqualTo((1, (bool?)false));
        await Assert.That(afterShow).IsEqualTo(2);
        await Assert.That(afterQuit).IsEqualTo(1);
    }

    /// The factory shows the window it builds, as the app's does, so the first show is counted though the window is visible.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_first_show_sends_a_cold_start_and_a_return_from_the_tray_a_warm_one() {
        using var probe = new UsageProbe();
        await AvaloniaSession.DispatchAsync(() => {
            var coordinator = Shown(probe.Usage, AppOpenEntry.Launch);
            coordinator.Window!.Close();
            Dispatcher.UIThread.RunJobs();
            coordinator.ShowMainWindow(AppOpenEntry.Tray);
            Quit(coordinator);
        });

        await Assert.That(probe.Values("app_opened", "entry")).IsEquivalentTo(["launch", "tray"], CollectionOrdering.Matching);
        await Assert.That(probe.Values("app_opened", "is_cold_start")).IsEquivalentTo(["true", "false"], CollectionOrdering.Matching);
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Showing_a_visible_window_sends_nothing() {
        using var probe = new UsageProbe();
        await AvaloniaSession.DispatchAsync(() => {
            var coordinator = Shown(probe.Usage, AppOpenEntry.Launch);
            coordinator.ShowMainWindow(AppOpenEntry.Dock);
            Quit(coordinator);
        });

        await Assert.That(probe.Values("app_opened", "entry")).IsEquivalentTo(["launch"]);
    }

    /// A held launch shows its update progress instead of the window, which is no open.
    [Test]
    public async Task A_held_launch_sends_nothing() {
        using var probe = new UsageProbe();
        var coordinator = new MainWindowCoordinator(() => throw new InvalidOperationException("built the main window"), usage: probe.Usage) {
            ShowInstead = () => { },
        };

        coordinator.ShowMainWindow(AppOpenEntry.Tray);

        await Assert.That(probe.Sent("app_opened")).IsEmpty();
    }

    static MainWindowCoordinator Shown(DesktopUsage? usage = null, AppOpenEntry entry = AppOpenEntry.Other) {
        var coordinator = new MainWindowCoordinator(() => {
            var window = new MainWindow();
            window.Show();
            return window;
        }, usage: usage);
        coordinator.ShowMainWindow(entry);
        return coordinator;
    }

    static void Quit(MainWindowCoordinator coordinator) {
        coordinator.QuitInProgress = true;
        coordinator.Window?.Close();
        Dispatcher.UIThread.RunJobs();
    }
}
