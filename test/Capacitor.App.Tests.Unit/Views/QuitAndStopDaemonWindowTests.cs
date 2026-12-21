using System.Reactive.Subjects;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;

namespace Capacitor.App.Tests.Unit.Views;

public class QuitAndStopDaemonWindowTests {
    static QuitAndStopDaemonWindow Show(Func<Task<bool>> stop) {
        var window = new QuitAndStopDaemonWindow {
            DataContext = new QuitAndStopDaemonViewModel(
                new BehaviorSubject<DaemonActivity?>(new DaemonActivity(3, true)), () => true, stop, () => { }),
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(false)]
    [Arguments(true)]
    public Task Enter_does_not_stop_the_daemon_and_Escape_closes(bool stopFocused) => AvaloniaSession.RunOnUiAsync(async () => {
        var stops = 0;
        var window = Show(() => { stops++; return Task.FromResult(true); });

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
        var stop = new TaskCompletionSource<bool>();
        var window = Show(() => stop.Task);
        var vm = window.ViewModel!;
        using var run = vm.StopCommand.Execute().Subscribe(_ => { });
        Dispatcher.UIThread.RunJobs();

        window.Close();
        await Assert.That(window.IsVisible).IsTrue();

        stop.SetResult(false);
        for (var i = 0; i < 50 && vm.IsStopping; i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); }
        await Assert.That(vm.HasFailed).IsTrue();
        await Assert.That(window.IsVisible).IsTrue();

        window.Close();
        await Assert.That(window.IsVisible).IsFalse();
    });
}
