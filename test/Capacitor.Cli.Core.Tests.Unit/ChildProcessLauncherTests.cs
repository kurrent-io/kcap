using System.Diagnostics;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Core.Tests.Unit;

/// Linux ties <c>PR_SET_PDEATHSIG</c> to the forking thread, and lists each thread's own children in
/// <c>/proc/thread-self/children</c>
[RunOn(OS.Linux)]
public class ChildProcessLauncherTests {
    /// A child started from a short-lived thread is not that thread's child, so the thread's exit cannot
    /// signal it.
    [Test]
    public async Task Child_is_not_forked_by_the_calling_thread() {
        Process? child           = null;
        var      callerChildren = "";

        var caller = new Thread(() => {
            child          = ChildProcessLauncher.Start(new ProcessStartInfo("sleep", ["30"]));
            callerChildren = File.ReadAllText("/proc/thread-self/children");
        });
        caller.Start();
        caller.Join();

        try {
            await Assert.That(child).IsNotNull();
            await Assert.That(callerChildren.Split(' ', StringSplitOptions.RemoveEmptyEntries)).DoesNotContain(child!.Id.ToString());
        } finally {
            child?.Kill();
            child?.Dispose();
        }
    }
}
