using System.Collections.Concurrent;
using System.Diagnostics;

namespace Capacitor.Cli.Core;

/// <summary>
/// Starts long-lived children from one dedicated thread that lives as long as the process. On Linux a
/// child that binds to its parent's death (<c>PR_SET_PDEATHSIG</c>, as Grok does) is signalled when the
/// THREAD that forked it exits, and a thread-pool thread retires once idle, so a child started from one
/// would be killed mid-run. A short probe that is waited on may still start where it is.
/// </summary>
public static class ChildProcessLauncher {
    static readonly BlockingCollection<Request> Queue = StartThread();

    /// <summary>Starts <paramref name="psi"/> as <see cref="Process.Start(ProcessStartInfo)"/> would,
    /// exceptions included, but from the launcher's own thread.</summary>
    public static Process? Start(ProcessStartInfo psi) {
        var request = new Request(psi);
        Queue.Add(request);

        return request.Completion.Task.GetAwaiter().GetResult();
    }

    static BlockingCollection<Request> StartThread() {
        var queue = new BlockingCollection<Request>();

        new Thread(() => {
            foreach (var request in queue.GetConsumingEnumerable()) {
                try {
                    request.Completion.SetResult(Process.Start(request.Psi));
                } catch (Exception ex) {
                    request.Completion.SetException(ex);
                }
            }
        }) { IsBackground = true, Name = "kcap-child-launcher" }.Start();

        return queue;
    }

    sealed record Request(ProcessStartInfo Psi) {
        public TaskCompletionSource<Process?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
