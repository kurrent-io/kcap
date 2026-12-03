using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Harness.Antigravity.Engine;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

public class LaunchFailureDetailsTests {
    [TempDir] public required TempDir Tmp { get; init; }

    sealed class ThrowingFactory(Exception failure) : IHostedAgentRuntimeFactory {
        public string CliPath            => "unused";
        public string Vendor             => "claude";
        public bool   SupportsUnattended => false;
        public bool   IsAvailable()      => true;

        public Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) => throw failure;
    }

    static AppEngineLaunchException EngineFailure(string details) => new("engine_down", "the engine is down", details);

    static async Task<CaptureServerConnection> FailAsync(bool isPrivate, string? details) {
        var server = new CaptureServerConnection();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>());

        await orch.LaunchFailedUnlessPrivateAsync(isPrivate, "agent-1", "reason", details);

        return server;
    }

    [Test]
    public async Task Details_from_a_details_exception_reach_the_hub_capped_at_6000() {
        var details = LaunchFailureDetails.From(EngineFailure(new string('x', 9000)));
        var server  = await FailAsync(isPrivate: false, details);

        await Assert.That(server.LaunchFailedDetails.Single().Details!.Length).IsEqualTo(6000);
    }

    /// <summary>An engine's details end in its log tail, where the fatal line is, so the cut comes out of the middle.</summary>
    [Test]
    public async Task Over_long_details_keep_their_first_lines_and_their_last_line() {
        var details = "App version: 1.2.3; method=GetStatus\n"
                    + string.Join("\n", Enumerable.Range(0, 2000).Select(i => $"log line {i}"))
                    + "\nFATAL: the engine gave up";

        var capped = LaunchFailureDetails.From(EngineFailure(details))!;

        await Assert.That(capped.Length).IsLessThanOrEqualTo(LaunchFailureDetails.MaxLength);
        await Assert.That(capped).StartsWith("App version: 1.2.3; method=GetStatus\nlog line 0\n");
        await Assert.That(capped).EndsWith("\nFATAL: the engine gave up");
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public async Task The_cap_never_splits_a_surrogate_pair(int offset) {
        var details = new string('a', offset) + string.Concat(Enumerable.Repeat("\U0001F600", 5000));

        var capped = LaunchFailureDetails.From(EngineFailure(details))!;

        await Assert.That(capped.Length).IsLessThanOrEqualTo(LaunchFailureDetails.MaxLength);
        await Assert.That(Enumerable.Range(0, capped.Length).All(i =>
            !char.IsSurrogate(capped[i]) || char.IsSurrogatePair(capped, i) || (i > 0 && char.IsSurrogatePair(capped, i - 1)))).IsTrue();
    }

    /// <summary>The details carry an engine's error body and log tail, so a credential in them never reaches the server.</summary>
    [Test]
    public async Task A_credential_in_the_details_is_redacted_before_it_is_sent() {
        var details = LaunchFailureDetails.From(EngineFailure("engine log line\nAuthorization: Bearer test-secret-value"));

        await Assert.That(details).IsEqualTo("engine log line\nAuthorization: [REDACTED]");
    }

    [Test]
    public async Task Details_are_found_through_aggregate_and_inner_wrapping() {
        var inner      = EngineFailure("log line");
        var aggregated = new AggregateException(new InvalidOperationException("other"), new AggregateException(inner));
        var wrapped    = new InvalidOperationException("outer", new IOException("mid", inner));

        await Assert.That(LaunchFailureDetails.From(aggregated)).IsEqualTo("log line");
        await Assert.That(LaunchFailureDetails.From(wrapped)).IsEqualTo("log line");
    }

    [Test]
    public async Task Plain_exception_sends_no_details() {
        await Assert.That(LaunchFailureDetails.From(new InvalidOperationException("boom"))).IsNull();

        var server = await FailAsync(isPrivate: false, LaunchFailureDetails.From(new InvalidOperationException("boom")));

        await Assert.That(server.LaunchFailedDetails.Single().Details).IsNull();
    }

    [Test]
    public async Task Private_launch_sends_nothing() {
        var server = await FailAsync(isPrivate: true, "details");

        await Assert.That(server.LaunchFailedCalls).IsEmpty();
        await Assert.That(server.LaunchFailedDetails).IsEmpty();
    }

    [Test]
    public async Task Serialized_payload_omits_details_when_null() {
        var options = new JsonSerializerOptions();
        ServerConnection.ConfigureHubPayload(options);

        await Assert.That(JsonSerializer.Serialize(new LaunchFailed("a", "r"), options)).IsEqualTo("""{"agent_id":"a","reason":"r"}""");
        await Assert.That(JsonSerializer.Serialize(new LaunchFailed("a", "r", "d"), options)).IsEqualTo("""{"agent_id":"a","reason":"r","details":"d"}""");
    }

    [Test]
    public async Task A_launch_failing_with_an_engine_exception_reports_its_details_to_the_server() {
        var checkout = Tmp.CreateDir("checkout");
        var server   = new CaptureServerConnection();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(),
            new Dictionary<string, IHostedAgentLauncher> { ["claude"] = new SpyHostedAgentLauncher("claude", "spy-claude") },
            allowedRepoPath: checkout,
            extraRuntimeFactories: [new ThrowingFactory(new AggregateException(EngineFailure("engine log line")))]);

        await orch.HandleLaunchAgentForTest(
            new LaunchAgentCommand(AgentId: "agent-1", Prompt: "p", Model: "", Effort: null, RepoPath: checkout, Tools: null, AttachmentIds: null, Vendor: "claude"));

        await Assert.That(server.LaunchFailedDetails.Single()).IsEqualTo(("agent-1", "engine log line"));
    }
}
