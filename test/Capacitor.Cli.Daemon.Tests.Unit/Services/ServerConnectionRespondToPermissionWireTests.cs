using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>
/// Pins the daemon's relays against the server's <c>RespondToPermission</c> and <c>RespondToPermission2</c> hub
/// methods over a real SignalR hub. The protocol layer matches a positional invocation by argument count before the
/// hub body runs, so a <see cref="ServerConnection"/> double that overrides the invoke seam can never observe a
/// mismatch — only a hub declaring the server's parameter list can.
/// </summary>
public class ServerConnectionRespondToPermissionWireTests {
    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(15);

    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    sealed class Received {
        public TaskCompletionSource<(string Method, string SessionId, string RequestId, string Behavior, string? SettledBy)> Call { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The server's <c>RespondToPermissionRequest</c>, field for field.</summary>
    public sealed record ServerRespondToPermissionRequest(
        string       SessionId,
        string       RequestId,
        string       Behavior,
        JsonElement? ApplyPermissions    = null,
        JsonElement? UpdatedInput        = null,
        string?      SelectedOptionId    = null,
        string?      SelectedOptionLabel = null,
        string?      SettledBy           = null);

    /// <summary>
    /// A server that predates <c>RespondToPermission2</c>: <c>CapacitorHub.RespondToPermission</c>'s parameter list,
    /// verbatim. The trailing defaults exist for in-process C# callers only: over the wire all seven arguments must be sent.
    /// </summary>
    class PositionalHub(Received received) : Hub {
        protected Received Received { get; } = received;

        public Task RespondToPermission(
                string  sessionId,
                string  requestId,
                string  behavior,
                object? applyPermissions    = null,
                object? updatedInput        = null,
                string? selectedOptionId    = null,
                string? selectedOptionLabel = null
            ) {
            Received.Call.TrySetResult((nameof(RespondToPermission), sessionId, requestId, behavior, null));

            return Task.CompletedTask;
        }
    }

    sealed class RecordHub(Received received) : PositionalHub(received) {
        public Task RespondToPermission2(ServerRespondToPermissionRequest request) {
            Received.Call.TrySetResult((nameof(RespondToPermission2), request.SessionId, request.RequestId, request.Behavior, request.SettledBy));

            return Task.CompletedTask;
        }
    }

    sealed class TestServerConnection(DaemonConfig config)
        : ServerConnection(config, new FixedCredentialSource(), NullLoggerFactory.Instance,
                           NullLogger<ServerConnection>.Instance, TimeProvider.System);

    async Task<(WebApplication App, TestServerConnection Connection, Received Received)> StartAsync<THub>(CancellationToken ct) where THub : Hub {
        var received = new Received();
        var builder  = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(received);
        builder.Services.AddSignalR(o => o.EnableDetailedErrors = true)
            .AddJsonProtocol(o => {
                // The server's payload options: snake_case names, its records bound by reflection.
                ServerConnection.ConfigureHubPayload(o.PayloadSerializerOptions);
                o.PayloadSerializerOptions.TypeInfoResolverChain.Add(new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver());
            });

        var app = builder.Build();
        app.MapHub<THub>("/hubs/sessions");
        await app.StartAsync(ct);

        var connection = new TestServerConnection(new DaemonConfig {
            Name       = "test",
            ServerUrl  = app.Urls.Single(),
            ConfigRoot = Config.Root,
            Profiles   = Resolutions.None(Config.Root),
        });
        await connection.StartHubAsync(ct);

        return (app, connection, received);
    }

    [Test]
    public async Task Relay_lands_on_a_hub_declaring_the_servers_parameter_list() {
        using var cts = new CancellationTokenSource(HangGuard);
        var (app, conn, received) = await StartAsync<PositionalHub>(cts.Token);
        await using var _ = app;
        await using var __ = conn;

        var outcome = await conn
            .RespondToPermissionAsync("sess-1", "req-1", new PermissionDecision("allow", null, null))
            .WaitAsync(HangGuard);

        await Assert.That(outcome.Reason).IsNull();
        await Assert.That(outcome.Kind).IsEqualTo(ServerConnection.RespondOutcomeKind.Applied);
        await Assert.That(await received.Call.Task.WaitAsync(HangGuard)).IsEqualTo(("RespondToPermission", "sess-1", "req-1", "allow", (string?)null));

        await app.StopAsync(cts.Token);
    }

    /// <summary>A settlement names its cause where the server reads it, and a server too old to read it still has the
    /// request resolved.</summary>
    [Test]
    [Arguments(true,  "RespondToPermission2", "timeout")]
    [Arguments(false, "RespondToPermission",  null)]
    public async Task A_settlement_lands_naming_its_cause_where_the_server_reads_it(bool serverReadsCause, string method, string? settledBy) {
        using var cts = new CancellationTokenSource(HangGuard);
        var (app, conn, received) = serverReadsCause ? await StartAsync<RecordHub>(cts.Token) : await StartAsync<PositionalHub>(cts.Token);
        await using var _ = app;
        await using var __ = conn;

        var outcome = await conn
            .SettleAsync("sess-1", "req-1", new PermissionDecision("cancel", null, null), "timeout")
            .WaitAsync(HangGuard);

        await Assert.That(outcome.Reason).IsNull();
        await Assert.That(outcome.Kind).IsEqualTo(ServerConnection.RespondOutcomeKind.Applied);
        await Assert.That(await received.Call.Task.WaitAsync(HangGuard)).IsEqualTo((method, "sess-1", "req-1", "cancel", settledBy));

        await app.StopAsync(cts.Token);
    }
}
