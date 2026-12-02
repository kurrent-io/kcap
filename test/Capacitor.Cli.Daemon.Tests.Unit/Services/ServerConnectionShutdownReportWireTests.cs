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
/// The stopping token is cancelled before teardown begins, and what the daemon still owes the server then (its shutdown
/// notice, a refused launch, a refused input) must reach a real hub all the same.
/// </summary>
public class ServerConnectionShutdownReportWireTests {
    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(15);

    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    sealed class Received {
        public TaskCompletionSource<DaemonShutdownReport> Notice   { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<LaunchFailed>         Launch   { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string>               Rejected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    sealed class SessionsHub(Received received) : Hub {
        public void ReportDaemonShuttingDown(DaemonShutdownReport report) => received.Notice.TrySetResult(report);

        public void LaunchFailed(LaunchFailed failed) => received.Launch.TrySetResult(failed);

        public void SendInputRejected(Guid dispatchId, string agentId, string reason) => received.Rejected.TrySetResult(reason);
    }

    [Test]
    public async Task Reports_made_after_the_stopping_token_is_cancelled_still_reach_the_hub() {
        var received = new Received();
        var builder  = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(received);
        builder.Services.AddSignalR().AddJsonProtocol(o => ServerConnection.ConfigureHubPayload(o.PayloadSerializerOptions));

        await using var app = builder.Build();
        app.MapHub<SessionsHub>("/hubs/sessions");
        await app.StartAsync();

        var config = new DaemonConfig { Name = "test", ServerUrl = app.Urls.Single(), ConfigRoot = Config.Root, Profiles = Resolutions.None(Config.Root) };
        await using var conn = new ServerConnection(config, new FixedCredentialSource(), NullLoggerFactory.Instance,
            NullLogger<ServerConnection>.Instance, TimeProvider.System);
        using var guard = new CancellationTokenSource(HangGuard);
        await conn.StartHubAsync(guard.Token);
        conn.UseStoppingTokenForTest(new CancellationToken(canceled: true));

        await conn.ReportDaemonShuttingDownAsync(new DaemonShutdownReport("stop", KeepAgents: true));
        await conn.SendInputRejectedAsync(Guid.NewGuid(), "agent-1", "daemon_shutting_down");
        try {
            await conn.LaunchFailedAsync("agent-2", "daemon_shutting_down: refused").WaitAsync(HangGuard);
        } catch (OperationCanceledException) {
            // Asserted below: the hub never got it.
        }

        await Assert.That(await received.Notice.Task.WaitAsync(HangGuard)).IsEqualTo(new DaemonShutdownReport("stop", KeepAgents: true));
        await Assert.That(await received.Rejected.Task.WaitAsync(HangGuard)).IsEqualTo("daemon_shutting_down");
        await Assert.That((await received.Launch.Task.WaitAsync(HangGuard)).AgentId).IsEqualTo("agent-2");

        await app.StopAsync(guard.Token);
    }
}
