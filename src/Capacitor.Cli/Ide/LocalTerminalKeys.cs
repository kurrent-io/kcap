using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Ide;

/// <summary>Presses a key in a local agent's terminal: attaches to it, writes the key and lets go. The key reaches the
/// terminal whoever else has it open, as one typed in the desktop app's terminal tab does.</summary>
internal static class LocalTerminalKeys {
    /// <summary>A daemon that takes the connection but never answers the attach would otherwise hold the call open.</summary>
    static readonly TimeSpan AttachTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Null once the key is written to the daemon's attach socket, which the daemon then passes to the terminal
    /// without answering, or why it was not: <c>read_only</c> where the daemon gives a
    /// read-only attach, as it does for a protected agent, <c>not_running</c> where the agent exited, <c>failed</c> where the attach failed or the daemon refused
    /// it, <c>unconfirmed</c> where the write did not complete and part of it may have reached the daemon, or
    /// <c>daemon_unreachable</c> where the daemon took the connection and never answered or dropped it.</summary>
    public static async Task<string?> PressAsync(string socketPath, string agentId, byte[] key, TimeProvider time, CancellationToken ct) {
        var pressed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentAttachClient? client = null;
        client = new AgentAttachClient(socketPath, agentId,
            async (ack, _) => {
                if (ack.ReadOnlyReason is not null) {
                    pressed.TrySetResult("read_only");
                    return;
                }

                try {
                    pressed.TrySetResult(await client!.TrySendInputAsync(key).ConfigureAwait(false) ? null : "unconfirmed");
                } catch (Exception) {
                    pressed.TrySetResult("unconfirmed");
                }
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
