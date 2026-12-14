using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Ide;

/// <summary>Presses a key in a local agent's terminal: attaches to it, writes the key and lets go.</summary>
internal static class LocalTerminalKeys {
    /// <summary>A daemon that takes the connection but never answers the attach would otherwise hold the call open.</summary>
    static readonly TimeSpan AttachTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Null once the key is written, or why it was not: <c>read_only</c> where another client holds the
    /// terminal, <c>not_running</c> where the agent exited, <c>failed</c> where the daemon refused the attach, or
    /// <c>daemon_unreachable</c>.</summary>
    public static async Task<string?> PressAsync(string socketPath, string agentId, byte[] key, TimeProvider time, CancellationToken ct) {
        var pressed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentAttachClient? client = null;
        client = new AgentAttachClient(socketPath, agentId,
            async (ack, _) => {
                if (ack.ReadOnlyReason is not null) {
                    pressed.TrySetResult("read_only");
                    return;
                }

                await client!.SendInputAsync(key).ConfigureAwait(false);
                pressed.TrySetResult(null);
            },
            (_, _) => Task.CompletedTask, resizeOnAttach: false);

        await using (client.ConfigureAwait(false)) {
            using var deadline = new CancellationTokenSource(AttachTimeout, time);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            var run = client.RunAsync(1, 1, timeout.Token);
            var first = await Task.WhenAny(pressed.Task, run).ConfigureAwait(false);
            if (first == pressed.Task) {
                await client.DetachAsync().ConfigureAwait(false);
                return await pressed.Task.ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            try {
                return await run.ConfigureAwait(false) switch {
                    AttachOutcome.Exited => "not_running",
                    AttachOutcome.Failed => "failed",
                    _                    => "daemon_unreachable",
                };
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                return "daemon_unreachable";
            }
        }
    }
}
