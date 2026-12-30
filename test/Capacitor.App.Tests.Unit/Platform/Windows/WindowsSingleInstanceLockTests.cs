using System.Runtime.Versioning;
using Capacitor.App.Platform.Windows;
using TUnit.Core.Enums;

namespace Capacitor.App.Tests.Unit.Platform.Windows;

/// A Win32 mutex is re-entrant on its owning thread, so every acquirer here runs on a dedicated
/// thread — on a shared one the second TryAcquire would succeed and prove nothing.
[RunOn(OS.Windows)]
[SupportedOSPlatform("windows")]
public class WindowsSingleInstanceLockTests {
    static string UniqueName() => $"kcap-test-{Guid.NewGuid():N}";

    static Task<T> OnOwnThread<T>(Func<T> body) {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => {
            try { done.SetResult(body()); } catch (Exception ex) { done.SetException(ex); }
        }) { IsBackground = true };
        thread.Start();
        return done.Task;
    }

    [Test]
    public async Task A_second_launch_is_refused_and_asks_the_running_copy_to_show() {
        var name = UniqueName();
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var held = new ManualResetEventSlim();
        using var exit = new ManualResetEventSlim();
        var owner = OnOwnThread(() => {
            var guard = WindowsSingleInstanceLock.TryAcquire(name, TimeSpan.Zero);
            if (guard is not null) guard.ShowRequested += () => shown.TrySetResult();
            held.Set();
            exit.Wait(); // a thread that ends abandons the mutex, which would free it
            return guard;
        });
        held.Wait();

        var second = await OnOwnThread(() => WindowsSingleInstanceLock.TryAcquire(name, TimeSpan.Zero));
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        exit.Set();
        using var first = await owner;

        await Assert.That(first).IsNotNull();
        await Assert.That(second).IsNull();
    }

    /// Windows starts the app with the link as its argument, so a click while it runs arrives as a second launch.
    [Test]
    public async Task A_second_launch_with_a_link_hands_the_link_to_the_running_copy_instead_of_showing_it() {
        var name = UniqueName();
        var opened = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shown = false;
        using var held = new ManualResetEventSlim();
        using var exit = new ManualResetEventSlim();
        var owner = OnOwnThread(() => {
            var guard = WindowsSingleInstanceLock.TryAcquire(name, TimeSpan.Zero);
            if (guard is not null) {
                guard.LinkRequested += link => opened.TrySetResult(link);
                guard.ShowRequested += () => shown = true;
            }
            held.Set();
            exit.Wait();
            return guard;
        });
        held.Wait();
        const string link = "kcap://sessions/s1?server=https%3A%2F%2Facme.kcap.ai";

        var second = await OnOwnThread(() => WindowsSingleInstanceLock.TryAcquire(name, TimeSpan.Zero, link: link));
        var received = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        exit.Set();
        using var first = await owner;

        await Assert.That(second).IsNull();
        await Assert.That(received).IsEqualTo(link);
        await Assert.That(shown).IsFalse();
    }

    /// A launch that connects first but writes late still opens before a later click, which is the one left open.
    [Test]
    public async Task Links_are_raised_in_the_order_their_launches_connected() {
        var name = UniqueName();
        var opened = new List<string>();
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var held = new ManualResetEventSlim();
        using var exit = new ManualResetEventSlim();
        var owner = OnOwnThread(() => {
            var guard = WindowsSingleInstanceLock.TryAcquire(name, TimeSpan.Zero);
            if (guard is not null)
                guard.LinkRequested += link => {
                    lock (opened) {
                        opened.Add(link);
                        if (opened.Count == 2) both.TrySetResult();
                    }
                };
            held.Set();
            exit.Wait();
            return guard;
        });
        held.Wait();

        await using (var first = new System.IO.Pipes.NamedPipeClientStream(".", $"{name}.links", System.IO.Pipes.PipeDirection.Out)) {
            first.Connect(5000);
            await using (var second = new System.IO.Pipes.NamedPipeClientStream(".", $"{name}.links", System.IO.Pipes.PipeDirection.Out)) {
                second.Connect(5000);
                second.Write("kcap://agents/second"u8);
            }
            await Task.Delay(300);
            first.Write("kcap://agents/first"u8);
        }
        await both.Task.WaitAsync(TimeSpan.FromSeconds(5));
        exit.Set();
        using var guard = await owner;

        await Assert.That(opened).IsEquivalentTo(["kcap://agents/first", "kcap://agents/second"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// Windows starts the uninstall as a second launch; the copy already running is the one that can ask first.
    [Test]
    public async Task A_launch_that_came_to_uninstall_asks_the_running_copy_for_its_uninstall_not_its_window() {
        var name = UniqueName();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shown = false;
        using var held = new ManualResetEventSlim();
        using var exit = new ManualResetEventSlim();
        var owner = OnOwnThread(() => {
            var guard = WindowsSingleInstanceLock.TryAcquire(name, TimeSpan.Zero);
            if (guard is not null) {
                guard.UninstallRequested += () => asked.TrySetResult();
                guard.ShowRequested += () => shown = true;
            }
            held.Set();
            exit.Wait();
            return guard;
        });
        held.Wait();

        var second = await OnOwnThread(() => WindowsSingleInstanceLock.TryAcquire(name, TimeSpan.Zero, uninstall: true));
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        exit.Set();
        using var first = await owner;

        await Assert.That(second).IsNull();
        await Assert.That(shown).IsFalse();
    }

    /// The copy that holds the lock subscribes only once its app is up, and the launch that asked does not wait for it.
    [Test]
    public async Task An_uninstall_asked_for_before_the_running_copy_listens_reaches_its_first_listener() {
        var name = UniqueName();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var held = new ManualResetEventSlim();
        using var listen = new ManualResetEventSlim();
        using var exit = new ManualResetEventSlim();
        var owner = OnOwnThread(() => {
            var guard = WindowsSingleInstanceLock.TryAcquire(name, TimeSpan.Zero);
            held.Set();
            listen.Wait();
            if (guard is not null) guard.UninstallRequested += () => asked.TrySetResult();
            exit.Wait();
            return guard;
        });
        held.Wait();

        try {
            var second = await OnOwnThread(() => WindowsSingleInstanceLock.TryAcquire(name, TimeSpan.Zero, uninstall: true));
            // Only once the lock's own wait has taken the signal is the request one a late listener could miss. Taking
            // it here instead means that wait has not run yet, so it is put back. Its callback may still be queued when
            // the listener is added, and that order delivers too: HeldRequestTests pins the held one on its own.
            using (var signal = EventWaitHandle.OpenExisting($@"Local\{name}.uninstall")) {
                for (var attempt = 0; attempt < 250 && signal.WaitOne(0); attempt++) {
                    signal.Set();
                    await Task.Delay(20);
                }
            }
            listen.Set();
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.That(second).IsNull();
        } finally {
            // A failure above must not leave the owner thread waiting on events this method is about to dispose.
            listen.Set();
            exit.Set();
            using var first = await owner;
        }
    }

    [Test]
    public async Task A_relaunch_waits_for_the_old_copy_to_exit_and_then_takes_the_lock() {
        var name = UniqueName();
        using var held = new ManualResetEventSlim();
        using var exit = new ManualResetEventSlim();
        var oldCopy = OnOwnThread(() => {
            var guard = WindowsSingleInstanceLock.TryAcquire(name, TimeSpan.Zero);
            held.Set();
            exit.Wait();
            return guard; // the thread ends still owning the mutex, as a process exit does
        });
        held.Wait();

        var relaunch = OnOwnThread(() => WindowsSingleInstanceLock.TryAcquire(name, TimeSpan.FromSeconds(10)));
        await Task.Delay(200);
        await Assert.That(relaunch.IsCompleted).IsFalse();
        exit.Set();

        using var old = await oldCopy;
        await Assert.That(old).IsNotNull();
        using var next = await relaunch.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(next).IsNotNull();
    }

    [Test]
    public async Task The_lock_name_ignores_path_case_and_carries_no_backslash() {
        var lower = WindowsSingleInstanceLock.NameFor(@"C:\Users\someone\AppData\Local\kcap\current\kcap-desktop.exe");
        var upper = WindowsSingleInstanceLock.NameFor(@"C:\USERS\SOMEONE\APPDATA\LOCAL\KCAP\CURRENT\KCAP-DESKTOP.EXE");
        var other = WindowsSingleInstanceLock.NameFor(@"C:\src\kcap-cli\src\Capacitor.App\bin\Debug\net10.0\kcap-desktop.exe");

        await Assert.That(upper).IsEqualTo(lower);
        await Assert.That(other).IsNotEqualTo(lower);
        await Assert.That(lower).DoesNotContain("\\");
    }
}
