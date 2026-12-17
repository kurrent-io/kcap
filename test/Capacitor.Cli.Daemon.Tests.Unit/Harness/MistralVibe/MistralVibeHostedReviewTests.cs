using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Harness.Codex;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Acp;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.MistralVibe;

/// <summary>A Vibe review launch through the factory, against a fake <c>vibe-acp</c>.</summary>
public class MistralVibeHostedReviewTests {
    const string Installed = "3.2.4";

    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }
    [TempDir]         public required TempDir         Tmp     { get; init; }
    [TempHome]        public required TempHome        Home    { get; init; }

    DaemonConfig Config(bool enabled = true) {
        var config = new DaemonConfig {
            Store = Daemons.Store, Name = "test-daemon", DaemonEpoch = "epoch-1", Home = Home,
            Binaries = TestBinaries.Searching(Tmp, "vibe-acp"), MistralVibeUnattendedReviewerEnabled = enabled,
        };
        AcpHostedAgentRuntimeFactory.VersionStoreFor(config, AcpVendorDescriptors.MistralVibe.Vendor).Affirm(Installed);
        return config;
    }

    static AcpHostedAgentRuntimeFactory Factory(DaemonConfig config, FakeAcpAgent? fake = null) => new(
        descriptor: AcpVendorDescriptors.MistralVibe,
        config: config,
        loggerFactory: NullLoggerFactory.Instance,
        connection: new StubServerConnection(),
        connectionSource: _ => (fake!.ClientWriteStream, fake.ClientReadStream, new FakeAcpProcess()),
        timeProvider: TimeProvider.System,
        resolveVendorVersion: _ => Installed);

    static RuntimeStartContext Ctx(bool isReviewFlow) =>
        new(AgentId: "agent-1", Vendor: "mistral-vibe", SourceRepoPath: "/repo",
            Worktree: new WorktreeInfo(Path: "/abs/wt", Branch: "b", SourceRepo: "/repo"), Prompt: "",
            Model: null, Effort: null, Tools: null,
            IsReview: false, IsReviewFlow: isReviewFlow, Review: null,
            Cols: 80, Rows: 24, ServerUrl: "http://kcap.test", DaemonBridgeUrl: null, CapacitorPath: "/usr/local/bin/kcap");

    static JsonElement SessionNew(string mode) => JsonElement.Parse(
        $$$"""{"sessionId":"{{{FakeAcpAgent.FixedSessionId}}}","modes":{"currentModeId":"{{{mode}}}","availableModes":[]}}""");

    [Test]
    public async Task The_daemon_advertises_vibe_as_an_unattended_reviewer() {
        var config = Config();

        var capability = DaemonRunner.ComputeUnattendedVendorCapabilities([Factory(config)], config, CodexTransportResolution.Unresolved).Single();

        await Assert.That(capability.Vendor).IsEqualTo("mistral-vibe");
        await Assert.That(capability.LauncherPolicyVersion).IsEqualTo("mistral-vibe-unattended-v1");
    }

    [Test]
    public async Task A_disabled_reviewer_is_withheld_with_its_reason() {
        var status = DaemonRunner.ClassifyUnattendedVendors([Factory(Config(enabled: false))]).Single();

        await Assert.That(status.Advertised).IsFalse();
        await Assert.That(status.WithheldReason!).StartsWith("mistral_vibe_unattended_reviewer_disabled");
    }

    /// <summary>An organization's policy can start Vibe in another mode, where the reviewer would either ask
    /// for everything or be asked nothing. A person's own agent may use any mode.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Only_a_review_launch_needs_smart_approve(bool isReviewFlow) {
        await using var fake = new FakeAcpAgent();
        using var cts = new CancellationTokenSource();
        fake.SetSessionNewResult(SessionNew("auto-approve"));
        var run   = fake.RunAsync(cts.Token);
        var start = Factory(Config(), fake).StartAsync(Ctx(isReviewFlow), cts.Token).WaitAsync(HangGuard);

        if (isReviewFlow) {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => start);
            await Assert.That(ex!.Message).StartsWith("acp_session_mode_mismatch");
        } else {
            await (await start).Runtime.DisposeAsync();
        }

        await cts.CancelAsync();
        try { await run.WaitAsync(HangGuard); } catch (OperationCanceledException) { }
    }

    /// <summary>The whole path of a result call Vibe asks about: the name it was announced under, the random
    /// server name this launch sent, and the answer. Another call in the same shape is refused, and the
    /// reviewer is still there to carry on.</summary>
    [Test]
    [Arguments(true,  "allow_once")]
    [Arguments(false, "reject_once")]
    public async Task A_prompt_is_answered_by_the_announced_tool(bool kcapTool, string expected) {
        await using var fake = new FakeAcpAgent();
        using var cts = new CancellationTokenSource();
        fake.SetSessionNewResult(SessionNew("smart-approve"));
        var run     = fake.RunAsync(cts.Token);
        var start   = await Factory(Config(), fake).StartAsync(Ctx(isReviewFlow: true), cts.Token).WaitAsync(HangGuard);
        var runtime = (AcpHostedAgentRuntime)start.Runtime;

        var server = fake.ReceivedCalls.Single(c => c.Method == "session/new").Params!.Value
            .GetProperty("mcpServers")[0].GetProperty("name").GetString()!;
        await Assert.That(server).StartsWith("kcap-flow-result-");
        var tool = kcapTool ? $"mcp_{server.Replace('-', '_')}.submit_review_result" : "bash";

        fake.EnqueuePromptScript([
            FakeAcpAgent.BuildSessionUpdateNotification(FakeAcpAgent.FixedSessionId, JsonElement.Parse(
                $$$"""{"sessionUpdate":"tool_call","toolCallId":"effect-1","title":"{{{tool}}}","kind":"other","_meta":{"tool_name":"{{{tool}}}"}}""")),
        ], JsonElement.Parse("""{"stopReason":"end_turn"}"""));
        await runtime.SendUserInputAsync("announce").WaitAsync(HangGuard);
        // The fake sends a queued request with the next prompt it gets, so the first one has to be over.
        while ((await runtime.Envelopes.ReadAsync().AsTask().WaitAsync(HangGuard)).Kind != AcpEventKind.ToolCall) { }

        fake.EnqueuePermissionRequestDuringNextPrompt("""{"toolCallId":"effect-1"}""", """
            [{"optionId":"allow_once","name":"Allow once","kind":"allow_once"},{"optionId":"reject_once","name":"Deny","kind":"reject_once"}]
            """);
        await runtime.SendUserInputAsync("ask").WaitAsync(HangGuard);

        var deadline = DateTime.UtcNow + HangGuard;
        while (fake.LastServerRequestResponse is null && DateTime.UtcNow < deadline) await Task.Delay(10);

        await Assert.That(fake.LastServerRequestResponse!.Value.GetProperty("outcome").GetProperty("optionId").GetString()).IsEqualTo(expected);
        await Assert.That(runtime.Verdict).IsNull();

        await runtime.DisposeAsync();
        await cts.CancelAsync();
        try { await run.WaitAsync(HangGuard); } catch (OperationCanceledException) { }
    }

    sealed class FakeAcpProcess : IAcpProcess {
        readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int  Pid       { get; } = 4242;
        public bool HasExited { get; private set; }
        public int? ExitCode  { get; private set; }
        public Task WaitForExitAsync(TimeSpan? timeout = null) => _exited.Task;
        public Task TerminateAsync(TimeSpan? timeout = null) { HasExited = true; ExitCode = 0; _exited.TrySetResult(); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class StubServerConnection() : ServerConnection(
        new() { Name = "test", ServerUrl = "http://127.0.0.1:1" },
        new FixedCredentialSource(),
        NullLoggerFactory.Instance,
        NullLogger<ServerConnection>.Instance, TimeProvider.System);
}
