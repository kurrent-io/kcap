using System.Reactive.Subjects;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;

namespace Capacitor.App.Tests.Unit.Views;

public class QuitAndStopDaemonWindowTests {
    static QuitAndStopDaemonWindow Show(Func<Task<QuitStopResult>> stop, Action? quit = null) {
        var window = new QuitAndStopDaemonWindow {
            DataContext = new QuitAndStopDaemonViewModel(
                new BehaviorSubject<DaemonActivity?>(new DaemonActivity(3, true)), () => true, stop, quit ?? (() => { })),
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    /// With no pointer, the names past the fold are reached by focusing the text.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_long_list_of_agents_scrolls_from_the_keyboard() => AvaloniaSession.RunOnUiAsync(async () => {
        string[] names = [.. Enumerable.Range(1, 30).Select(n => $"agent {n:00}")];
        var window = Show(() => Task.FromResult(new QuitStopResult(true, new AgentsNotResuming(names, true))));
        try {
            window.StopButton.Command!.Execute(null);
            Dispatcher.UIThread.RunJobs();

            await Assert.That(window.MessageScroll.Focus()).IsTrue();
            window.KeyPressQwerty(PhysicalKey.PageDown, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            await Assert.That(window.MessageScroll.Offset.Y).IsGreaterThan(0);
        } finally {
            // Without its view model nothing holds the close.
            window.DataContext = null;
            window.Close();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(false)]
    [Arguments(true)]
    public Task Enter_does_not_stop_the_daemon_and_Escape_closes(bool stopFocused) => AvaloniaSession.RunOnUiAsync(async () => {
        var stops = 0;
        var window = Show(() => { stops++; return Task.FromResult(QuitStopResult.Failed); });

        if (stopFocused) await Assert.That(window.StopButton.Focus()).IsTrue();
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        await Assert.That(stops).IsEqualTo(0);
        await Assert.That(window.IsVisible).IsTrue();

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        await Assert.That(window.IsVisible).IsFalse();
        await Assert.That(stops).IsEqualTo(0);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_window_stays_open_while_the_daemon_stops_and_after_a_failure() => AvaloniaSession.RunOnUiAsync(async () => {
        var stop = new TaskCompletionSource<QuitStopResult>();
        var window = Show(() => stop.Task);
        var vm = window.ViewModel!;
        using var run = vm.StopCommand.Execute().Subscribe(_ => { });
        Dispatcher.UIThread.RunJobs();

        window.Close();
        await Assert.That(window.IsVisible).IsTrue();

        stop.SetResult(QuitStopResult.Failed);
        for (var i = 0; i < 50 && vm.IsStopping; i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); }
        await Assert.That(vm.HasFailed).IsTrue();
        await Assert.That(window.IsVisible).IsTrue();

        window.Close();
        await Assert.That(window.IsVisible).IsFalse();
    });

    /// The daemon is already stopped, so closing the notice must not leave the app running without it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(false)]
    [Arguments(true)]
    public Task Closing_the_notice_or_pressing_Enter_on_it_quits(bool enter) => AvaloniaSession.RunOnUiAsync(async () => {
        var quits = 0;
        var window = Show(() => Task.FromResult(new QuitStopResult(true, new AgentsNotResuming(["a"], true))), () => quits++);
        try {
            using var run = window.ViewModel!.StopCommand.Execute().Subscribe(_ => { });
            for (var i = 0; i < 50 && window.ViewModel.NotResuming is null; i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); }
            await Assert.That(quits).IsEqualTo(0);

            if (enter) {
                window.StopButton.Focus();
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
            } else {
                window.Close();
            }

            await Assert.That(quits).IsEqualTo(1);
        } finally {
            // Without its view model nothing holds the close.
            window.DataContext = null;
            window.Close();
        }
        await Assert.That(window.IsVisible).IsFalse();
    });
}
