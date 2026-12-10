using System.Diagnostics;

namespace Capacitor.Cli.Core;

/// <summary>
/// Starts each child from a thread of its own that lives until the child exits. On Linux a child that binds
/// to its parent's death (<c>PR_SET_PDEATHSIG</c>, as Grok does) is signalled when the THREAD that forked it
/// exits, and a thread-pool thread retires once idle, so a child started from one would be killed mid-run.
/// A thread per child also keeps a start that hangs from holding up any other.
/// </summary>
public static class ChildProcessLauncher {
    /// <summary>Starts <paramref name="psi"/> as <see cref="Process.Start(ProcessStartInfo)"/> would,
    /// exceptions included, but from a thread that outlives the call.</summary>
    public static Process? Start(ProcessStartInfo psi) {
        var started = new TaskCompletionSource<Process?>(TaskCreationOptions.RunContinuationsAsynchronously);

        new Thread(() => {
            Process? child;

            try {
                child = Process.Start(psi);
            } catch (Exception ex) {
                started.SetException(ex);

                return;
            }

            // Only Linux ties a child to its forking thread. There a handle of its own, taken before the caller has its
            // Process to dispose, holds this thread until the child exits.
            using var held = child is null || !OperatingSystem.IsLinux() ? null : HandleOf(child.Id);
            started.SetResult(child);
            held?.WaitForExit();
        }, maxStackSize: 256 * 1024) { IsBackground = true, Name = "kcap-child-parent" }.Start();

        return started.Task.GetAwaiter().GetResult();
    }

    static Process? HandleOf(int pid) {
        try {
            return Process.GetProcessById(pid);
        } catch (ArgumentException) {
            return null; // already exited
        }
    }
}
