using System.Net.Sockets;
using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>A daemon control socket that accepts connections one at a time, reads one frame on each and
/// answers it.</summary>
static class FakeControlSocket {
    public static LocalFrame HelloReply(string name, params string[] capabilities) =>
        LocalFrame.HelloJson(FrameType.HelloReply,
            JsonSerializer.Serialize(new HelloReplyDto(1, "9.9.9", name, [.. capabilities]), HelloIpcJsonContext.Default.HelloReplyDto));

    /// <param name="reply">Null closes the connection without answering, as a daemon that cannot decode the frame does.</param>
    /// <param name="beforeReply">Runs before the client can see the reply or the close.</param>
    /// <param name="afterReply">Runs after them, racing the client.</param>
    /// <returns>The frame the client sent.</returns>
    public static async Task<LocalFrame?> AnswerOnce(
            DaemonStore store, string name, LocalFrame? reply, Action? beforeReply = null, Action? afterReply = null) =>
        (await AnswerInOrder(store, name, [reply], beforeReply: beforeReply, afterReply: afterReply))[0];

    /// <summary>Answers one connection per reply, in order; a null reply closes that connection unanswered.</summary>
    /// <param name="ledger">Keeps each answered connection open until the client closes it, and counts both.</param>
    /// <param name="beforeReply">Runs before each reply.</param>
    /// <param name="afterReply">Runs once the last reply is written.</param>
    /// <returns>The frames the client sent, one per connection.</returns>
    public static Task<IReadOnlyList<LocalFrame?>> AnswerInOrder(
            DaemonStore store, string name, IReadOnlyList<LocalFrame?> replies, ConnectionLedger? ledger = null,
            Action? beforeReply = null, Action? afterReply = null) {
        store.EnsureDirectory();
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(store.SocketPath(name)));
        listener.Listen(replies.Count);

        return Task.Run<IReadOnlyList<LocalFrame?>>(async () => {
            var received = new List<LocalFrame?>();

            using (listener) {
                foreach (var reply in replies) {
                    var connection = await listener.AcceptAsync();
                    ledger?.Accepted();

                    try {
                        await using var stream = new NetworkStream(connection, ownsSocket: false);
                        received.Add(await FrameCodec.ReadAsync(stream, CancellationToken.None));
                        beforeReply?.Invoke();
                        if (reply is not null) await FrameCodec.WriteAsync(stream, reply, CancellationToken.None);
                    } finally {
                        if (ledger is null) connection.Dispose();
                        else _ = ledger.ReleaseAsync(connection, waitForClient: reply is not null);
                    }
                }

                afterReply?.Invoke();
            }

            return received;
        });
    }
}
