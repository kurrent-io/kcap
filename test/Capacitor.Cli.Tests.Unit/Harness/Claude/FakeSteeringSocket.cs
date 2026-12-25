using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;

namespace Capacitor.Cli.Tests.Unit.Harness.Claude;

/// <summary>
/// A daemon's steering socket: it keeps each request's path and body, and answers it with what the test's answer
/// returns. A null answer closes the connection unanswered.
/// </summary>
sealed class FakeSteeringSocket : IAsyncDisposable {
    public delegate Task<(int Status, string Body)?> Answer(string path, string body, CancellationToken ct);

    readonly Socket                  _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    readonly CancellationTokenSource _stop     = new();
    readonly ConcurrentBag<Task>     _serving  = [];
    readonly Answer                  _answer;
    readonly Task                    _accepting;

    public ConcurrentQueue<(string Path, string Body)> Requests { get; } = new();

    /// <summary>A client closed its side before its answer was written.</summary>
    public bool ClosedBeforeAnswer { get; private set; }

    public FakeSteeringSocket(string path, Answer answer) {
        _answer = answer;
        _listener.Bind(new UnixDomainSocketEndPoint(path));
        _listener.Listen(16);
        _accepting = AcceptAsync();
    }

    public static FakeSteeringSocket Replying(string path, int status, string body) =>
        new(path, (_, _, _) => Task.FromResult<(int, string)?>((status, body)));

    /// <summary>Waits until the hook's own deadline ends the request.</summary>
    public static FakeSteeringSocket Silent(string path) =>
        new(path, async (_, _, ct) => {
            await Task.Delay(Timeout.Infinite, ct);

            return null;
        });

    async Task AcceptAsync() {
        while (!_stop.IsCancellationRequested) {
            Socket connection;

            try {
                connection = await _listener.AcceptAsync(_stop.Token);
            } catch (Exception) {
                return;
            }

            _serving.Add(ServeAsync(connection));
        }
    }

    async Task ServeAsync(Socket connection) {
        using (connection) {
            try {
                var received = new List<byte>();
                var chunk    = new byte[4096];
                int headEnd;

                while ((headEnd = IndexOfBlankLine(received)) < 0) {
                    var read = await connection.ReceiveAsync(chunk, SocketFlags.None, _stop.Token);
                    if (read == 0) return;
                    received.AddRange(chunk.AsSpan(0, read));
                }

                var head   = Encoding.ASCII.GetString([.. received], 0, headEnd).Split("\r\n");
                var length = head.Skip(1).Select(line => line.Split(':', 2))
                    .Where(header => header[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    .Select(header => int.Parse(header[1].Trim())).SingleOrDefault();

                while (received.Count < headEnd + 4 + length) {
                    var read = await connection.ReceiveAsync(chunk, SocketFlags.None, _stop.Token);
                    if (read == 0) return;
                    received.AddRange(chunk.AsSpan(0, read));
                }

                var path = head[0].Split(' ')[1];
                var body = Encoding.UTF8.GetString([.. received], headEnd + 4, length);
                Requests.Enqueue((path, body));

                if (await _answer(path, body, _stop.Token) is not var (status, text)) return;

                if (connection.Poll(0, SelectMode.SelectRead) && connection.Available == 0) ClosedBeforeAnswer = true;

                var content = Encoding.UTF8.GetBytes(text);
                var answer  = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {status} Answer\r\nContent-Type: application/json\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n");

                await connection.SendAsync((byte[])[.. answer, .. content], SocketFlags.None);
                connection.Shutdown(SocketShutdown.Send);
            } catch (Exception) {
                // The test is over, or the client went away.
            }
        }
    }

    static int IndexOfBlankLine(List<byte> bytes) {
        for (var i = 0; i + 3 < bytes.Count; i++) {
            if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n')
                return i;
        }

        return -1;
    }

    public async ValueTask DisposeAsync() {
        await _stop.CancelAsync();
        _listener.Dispose();
        await _accepting;
        await Task.WhenAll(_serving);
        _stop.Dispose();
    }
}
