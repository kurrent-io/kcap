using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Harness.Claude;

/// <summary>
/// A terminal session's hooks reaching the daemon that steers it, through the steering socket of this profile's daemon:
/// the one the steering mod finds. Nothing is sent while there is no socket, and the daemon hands back a prompt for a
/// session it does not hold.
/// </summary>
public sealed class SteeringSocketClient(DaemonStore store, ProfileContext profiles) {
    static readonly TimeSpan NoticeCap = TimeSpan.FromSeconds(1);

    /// <summary>Holds a prompt open until the daemon settles it, for as long as Claude lets the hook wait. Not taken
    /// when the daemon hands it back or has no such route, or the socket fails at any point: the terminal's dialog is
    /// then the only one.</summary>
    /// <returns>Taken, with the hook output to print when the answer came from kcap, and none when the terminal
    /// answered.</returns>
    public async Task<(bool Taken, string? Output)> HoldAsync(JsonObject prompt, CancellationToken ct) {
        if (SocketPath() is not { } path) return (false, null);

        try {
            using var client   = Client(path);
            using var content  = new StringContent(prompt.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("http://kcap/permission", content, ct);

            if (response.StatusCode != HttpStatusCode.OK) return (false, null);

            var reply = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));

            return reply?["taken"] is JsonValue taken && taken.TryGetValue<bool>(out var held) && held
                ? (true, reply["output"] is JsonObject output ? output.ToJsonString() : null)
                : (false, null);
        } catch (Exception) {
            return (false, null);
        }
    }

    /// <summary>Tells the daemon a call finished, which answers at the terminal a prompt it holds for that call. Capped
    /// like the hosted notices, and never past what the hook may still spend.</summary>
    public async Task NotifySettledAsync(JsonObject notice, HookBudget budget) {
        var remaining = budget.Remaining;
        var cap       = remaining < NoticeCap ? remaining : NoticeCap;

        if (cap <= TimeSpan.Zero || SocketPath() is not { } path) return;

        try {
            using var deadline = new CancellationTokenSource(cap, budget.Time);
            using var client   = Client(path);
            using var content  = new StringContent(notice.ToJsonString(), Encoding.UTF8, "application/json");
            using var _        = await client.PostAsync("http://kcap/settled", content, deadline.Token);
        } catch (Exception) {
            // A notice, never a hook outcome.
        }
    }

    string? SocketPath() {
        if (!SteeringIpc.Offered) return null;

        var path = store.SteeringSocketPath(DaemonNameResolver.Resolve([], profiles.DaemonName));

        return File.Exists(path) ? path : null;
    }

    /// <summary>Never through a proxy: one would turn the request line into an absolute URL the socket does not
    /// route.</summary>
    static HttpClient Client(string path) =>
        new(new SocketsHttpHandler {
            UseProxy = false,
            ConnectCallback = async (_, ct) => {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

                try {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);

                    return new NetworkStream(socket, ownsSocket: true);
                } catch {
                    socket.Dispose();

                    throw;
                }
            }
        }) { Timeout = Timeout.InfiniteTimeSpan };
}
