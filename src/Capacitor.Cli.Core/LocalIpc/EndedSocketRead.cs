using System.Net.Sockets;

namespace Capacitor.Cli.Core.LocalIpc;

/// Reads a stream without trusting a pending read to see the stream end. On Windows a Unix socket read that
/// starts just as the peer shuts down or closes can stay pending for good, although the socket already
/// reports the end and a new read returns it at once.
static class EndedSocketRead {
    static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);

    public static ValueTask<int> ReadAsync(Stream stream, Memory<byte> buffer, CancellationToken ct) =>
        OperatingSystem.IsWindows() && stream is NetworkStream { Socket: var socket }
            ? ReadAsync(token => stream.ReadAsync(buffer, token), () => HasEnded(socket), CheckInterval, TimeProvider.System, ct)
            : stream.ReadAsync(buffer, ct);

    /// <param name="read">Starts a read. Cancelling it must not lose bytes: it returns them or takes none.</param>
    /// <param name="hasEnded">Whether a new read would return at once with no bytes.</param>
    internal static async ValueTask<int> ReadAsync(
            Func<CancellationToken, ValueTask<int>> read, Func<bool> hasEnded, TimeSpan checkInterval,
            TimeProvider time, CancellationToken ct) {
        while (true) {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending = read(attempt.Token);
            if (pending.IsCompleted) return await pending.ConfigureAwait(false);

            var reading = pending.AsTask();
            while (await Task.WhenAny(reading, Task.Delay(checkInterval, time, attempt.Token)).ConfigureAwait(false) != reading) {
                if (ct.IsCancellationRequested || hasEnded()) break;
            }

            // Stops the pending read, or the delay that lost to it.
            await attempt.CancelAsync().ConfigureAwait(false);

            try {
                return await reading.ConfigureAwait(false);
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                // Abandoned because the stream has ended: the next read returns that.
            }
        }
    }

    static bool HasEnded(Socket socket) {
        try {
            return socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0;
        } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) {
            return false;
        }
    }
}
