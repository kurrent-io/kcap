using System.Net.Sockets;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>The connections a <see cref="FakeControlSocket"/> accepted, and how many of them are closed. Given one,
/// the fake keeps each answered connection open until the client closes its end.</summary>
sealed class ConnectionLedger {
    int accepted, closed;

    /// <summary>Every connection accepted so far is closed: by the client once answered, by the fake otherwise.</summary>
    public bool AllClosed => Volatile.Read(ref closed) == Volatile.Read(ref accepted);

    internal void Accepted() => Interlocked.Increment(ref accepted);

    internal async Task ReleaseAsync(Socket connection, bool waitForClient) {
        using (connection) {
            if (waitForClient) {
                var buffer = new byte[1];
                try {
                    while (await connection.ReceiveAsync(buffer, SocketFlags.None) > 0) { }
                } catch (SocketException) { }
            }
        }

        Interlocked.Increment(ref closed);
    }
}
