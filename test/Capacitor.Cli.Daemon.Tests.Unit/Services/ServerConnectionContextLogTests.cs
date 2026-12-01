using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Daemon.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// The context-log forwards answer a refusing or older server with no_grant, and pass every other answer and failure through.
public class ServerConnectionContextLogTests {
    static readonly ContextLogReadRequest LogRequest  = new("agent-a", "1", null, null);
    static readonly ContextSeedReadRequest SeedRequest = new("agent-a", "g1", null, 10);

    sealed class TestServerConnection(Exception? fails = null) : ServerConnection(
        new DaemonConfig { Name = "test", ServerUrl = "http://127.0.0.1:1" },
        new FixedCredentialSource(),
        NullLoggerFactory.Instance,
        NullLogger<ServerConnection>.Instance,
        TimeProvider.System) {
        public static readonly ContextLogReadResponse Log  = new(ContextLogReadOutcomes.Ok, "text", "9", "12", true);
        public static readonly ContextSeedPage        Seed = new([], "4", "12", ContextLogReadOutcomes.Ok);

        internal override Task<ContextLogReadResponse> InvokeReadContextLogRawAsync(ContextLogReadRequest request, CancellationToken ct) =>
            fails is null ? Task.FromResult(Log) : Task.FromException<ContextLogReadResponse>(fails);

        internal override Task<ContextSeedPage> InvokeReadContextSeedRawAsync(ContextSeedReadRequest request, CancellationToken ct) =>
            fails is null ? Task.FromResult(Seed) : Task.FromException<ContextSeedPage>(fails);
    }

    static readonly HubException MissingMethod =
        new("Failed to invoke 'ReadContextLog' due to an error on the server. HubException: Method does not exist.");

    [Test]
    public async Task A_hub_answer_is_returned_as_is() {
        var conn = new TestServerConnection();

        await Assert.That(await conn.ReadContextLogAsync(LogRequest, CancellationToken.None)).IsEqualTo(TestServerConnection.Log);
        await Assert.That(await conn.ReadContextSeedAsync(SeedRequest, CancellationToken.None)).IsEqualTo(TestServerConnection.Seed);
    }

    [Test]
    public async Task A_hub_exception_reads_as_no_grant() {
        var conn = new TestServerConnection(MissingMethod);

        var log  = await conn.ReadContextLogAsync(LogRequest, CancellationToken.None);
        var seed = await conn.ReadContextSeedAsync(SeedRequest, CancellationToken.None);

        await Assert.That(log.Outcome).IsEqualTo(ContextLogReadOutcomes.NoGrant);
        await Assert.That(log.Text).IsEqualTo("");
        await Assert.That(seed.Outcome).IsEqualTo(ContextLogReadOutcomes.NoGrant);
        await Assert.That(seed.Items).IsEmpty();
    }

    [Test]
    public async Task A_broken_transport_is_not_a_refusal() {
        var conn = new TestServerConnection(new InvalidOperationException("The connection is not active"));

        await Assert.That(async () => await conn.ReadContextLogAsync(LogRequest, CancellationToken.None)).Throws<InvalidOperationException>();
    }
}
