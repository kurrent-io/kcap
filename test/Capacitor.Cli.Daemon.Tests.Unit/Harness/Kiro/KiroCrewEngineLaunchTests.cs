using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Kiro;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Harness.Kiro;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Acp;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Kiro;

/// <summary>Hosting Kiro on a machine that has Kiro Crew's engine and no <c>kiro-cli</c>.</summary>
[ParallelLimiter<SubprocessLimit>]
public class KiroCrewEngineLaunchTests {
    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    static readonly KiroCrewEngine Engine = new("0.66.127-node22.23.4", "/crew", "/crew/node", "/crew/acp-server.js");

    [TempDir]         public required TempDir         Tmp     { get; init; }
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }

    DaemonConfig Config(string? kiroPath = null) {
        var config = new DaemonConfig {
            Binaries = BinaryProbe.Searching(Tmp.PathTo("bin")), Store = Daemons.Store, Name = "test-daemon", DaemonEpoch = "epoch-1",
            KiroUnattendedReviewerEnabled = true,
        };
        if (kiroPath is not null) config.KiroPath = kiroPath;

        return config;
    }

    static AcpHostedAgentRuntimeFactory Factory(
            DaemonConfig config, Func<KiroCrewEngine?>? findCrewEngine,
            Func<RuntimeStartContext, (Stream, Stream, IAcpProcess)>? connectionSource = null,
            Func<string, string?>? resolveVendorVersion = null, KiroCrewEngineCopies? crewEngineCopies = null, TimeProvider? time = null) => new(
        AcpVendorDescriptors.Kiro, config, NullLoggerFactory.Instance, new StubServerConnection(), time ?? TimeProvider.System,
        connectionSource, resolveVendorVersion, findCrewEngine: findCrewEngine, crewEngineCopies: crewEngineCopies);

    RuntimeStartContext Ctx(string prompt = "", string? model = null, bool isReviewFlow = false) =>
        new(AgentId: "agent-1", Vendor: "kiro", SourceRepoPath: "/repo",
            Worktree: new WorktreeInfo(Path: Tmp.Path, Branch: "b", SourceRepo: "/repo"), Prompt: prompt,
            Model: model, Effort: null, Tools: null,
            IsReview: false, IsReviewFlow: isReviewFlow, Review: null,
            Cols: 80, Rows: 24, ServerUrl: isReviewFlow ? "http://kcap.test" : null, DaemonBridgeUrl: null, CapacitorPath: "/usr/local/bin/kcap");

    [Test]
    public async Task Kiro_is_hosted_on_crews_engine_only_when_the_default_cli_is_missing() {
        await Assert.That(Factory(Config(), () => Engine).IsAvailable()).IsTrue();
        await Assert.That(Factory(Config(), () => null).IsAvailable()).IsFalse();
        await Assert.That(Factory(Config(Tmp.PathTo("gone", "kiro-cli")), () => Engine).IsAvailable()).IsFalse();
    }

    /// <summary>Crew's update replaces the engine's folder under a running daemon.</summary>
    [Test]
    public async Task Each_launch_runs_the_engine_crew_has_at_that_moment() {
        Skip.Unless(!OperatingSystem.IsWindows(), "The stand-in for Node is a shell script.");

        KiroCrewEngine EngineOf(string version) => new(version, Tmp.PathTo(version),
            Tmp.CreateExecutable(Path.Combine(version, "node"), $"#!/bin/sh\nprintf '%s\\n' \"$@\" > '{Tmp.PathTo(version, "argv")}'\n"),
            Tmp.PathTo(version, "acp-server.js"));

        var current = EngineOf("1.0.0");
        var factory = Factory(Config(), () => current);
        await Assert.That(async () => await factory.StartAsync(Ctx(), CancellationToken.None).WaitAsync(HangGuard)).Throws<AcpHostedAgentRuntime.AcpHandshakeFailedException>();

        current = EngineOf("2.0.0");
        await Assert.That(async () => await factory.StartAsync(Ctx(), CancellationToken.None).WaitAsync(HangGuard)).Throws<AcpHostedAgentRuntime.AcpHandshakeFailedException>();

        foreach (var version in (string[])["1.0.0", "2.0.0"])
            await Assert.That(await File.ReadAllLinesAsync(Tmp.PathTo(version, "argv")))
                .IsEquivalentTo(["--experimental-wasm-modules", Tmp.PathTo(version, "acp-server.js"), "--transport=stdio"]);
    }

    /// <summary>A full disk must not stop an agent that Crew's own folder can still run.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_agent_runs_from_kcaps_copy_unless_it_cannot_be_made(bool copyable) {
        Skip.Unless(!OperatingSystem.IsWindows(), "The stand-in for Node is a shell script.");

        const string version = "1.0.0";
        var folder = KiroCrewEngineTree.Create(Tmp, "crew", version);
        Tmp.CreateExecutable(KiroCrewEngineTree.NodePath(folder), $"#!/bin/sh\necho \"$0\" > '{Tmp.PathTo("ran")}'\n");
        var copies = copyable ? Tmp.PathTo("copies") : Tmp.CreateFile("copies");

        var factory = Factory(Config(), () => KiroCrewEngine.Read(folder), crewEngineCopies: new(copies));
        await Assert.That(async () => await factory.StartAsync(Ctx(), CancellationToken.None).WaitAsync(HangGuard)).Throws<AcpHostedAgentRuntime.AcpHandshakeFailedException>();

        await Assert.That((await File.ReadAllTextAsync(Tmp.PathTo("ran"))).Trim())
            .IsEqualTo(KiroCrewEngineTree.NodePath(copyable ? Path.Combine(copies, version) : folder));
    }

    /// <summary>No version has to be recorded first: every review launch checks the engine's limits itself.</summary>
    [Test]
    public async Task Crews_engine_is_offered_as_a_reviewer_unless_the_operator_switched_kiro_off() {
        await Assert.That(Factory(Config(), () => Engine).DescribeUnattendedSupport()).IsEqualTo(new UnattendedSupport(true, null));

        var config = Config();
        config.KiroUnattendedReviewerEnabled = false;
        var factory = Factory(config, () => Engine, _ => throw new InvalidOperationException("A refused reviewer must not spawn a process."));

        var support = factory.DescribeUnattendedSupport();
        await Assert.That(support.WithheldReason!).StartsWith("kiro_unattended_reviewer_disabled");
        var refused = await Assert.That(async () => await factory.StartAsync(Ctx(isReviewFlow: true), CancellationToken.None)).Throws<InvalidOperationException>();
        await Assert.That(refused!.Message).IsEqualTo(support.WithheldReason);
    }

    [Test]
    public async Task Only_a_review_runs_the_engine_with_an_untrusted_workspace_and_its_own_home() {
        foreach (var review in (bool[])[true, false]) {
            var psi = AcpHostedAgentRuntimeFactory.BuildProcessStartInfo(AcpVendorDescriptors.Kiro, Config(), Ctx(isReviewFlow: review), crewEngine: Engine);

            await Assert.That(psi.ArgumentList).IsEquivalentTo((string[])[
                "--experimental-wasm-modules", "/crew/acp-server.js", "--transport=stdio", .. review ? ["--workspace-trust=untrusted"] : (string[])[]]);
            await Assert.That(psi.Environment.TryGetValue("KIRO_HOME", out var home) && home!.StartsWith(Daemons.Store.StateDirectory("test-daemon"), StringComparison.Ordinal)).IsEqualTo(review);
        }
    }

    /// <summary>The limits are sent with the session, switched on and confirmed before the first prompt.</summary>
    [Test]
    public async Task A_review_is_prompted_only_after_the_engine_confirms_the_reviewer_profile() {
        await using var fake = new FakeAcpAgent();
        fake.VendorMethod = AnswerAsConfined;
        await StartReviewAsync(fake);

        var calls = fake.ReceivedCalls;
        await Assert.That(calls.Select(c => c.Method).Distinct()).IsEquivalentTo((string[])[
            "initialize", "session/new", "session/set_mode", "_kiro/permissions/explain", "session/prompt"]);
        await Assert.That(calls[^1].Method).IsEqualTo("session/prompt");

        var created = calls.Single(c => c.Method == "session/new").Params!.Value;
        var channel = created.GetProperty("mcpServers")[0].GetProperty("name").GetString()!;
        var profile = created.GetProperty("_meta").GetProperty("kiro").GetProperty("customAgents")[0];

        await Assert.That(calls.Single(c => c.Method == "session/set_mode").Params!.Value.GetProperty("modeId").GetString())
            .IsEqualTo(profile.GetProperty("id").GetString());
        // A branch can ship a profile of its own; one it can name could replace this one.
        await Assert.That(profile.GetProperty("id").GetString()!).Contains(channel);
        await Assert.That(profile.GetProperty("tools").EnumerateArray().Select(t => t.GetString()!)).IsEquivalentTo((string[])[
            "read_file", "list_directory", "file_search", "grep_search", $"@{channel}"]);
        await Assert.That(profile.GetProperty("includeMcpJson").GetBoolean()).IsFalse();
        await Assert.That(profile.GetProperty("includePowers").GetBoolean()).IsFalse();

        var rules = profile.GetProperty("permissions").GetProperty("rules").EnumerateArray().Select(r => r.GetRawText()).ToArray();
        foreach (var capability in (string[])["fs_write", "shell", "web_fetch", "web_search", "subagent", "skill", "power", "context", "diagnostics", "workflow", "sessions"])
            await Assert.That(rules).Contains($$"""{"capability":"{{capability}}","effect":"deny"}""");
        await Assert.That(rules).Contains("""{"capability":"fs_read","effect":"deny","match":["**"],"exclude":["./**"]}""");
        await Assert.That(rules).Contains("""{"capability":"fs_read","effect":"allow","match":["./**"]}""");
        var tools = KcapMcpRegistry.ReservedResultChannelUnattendedSafeTools.Order(StringComparer.Ordinal).Select(tool => $"\"{channel}/{tool}\"");
        await Assert.That(rules).Contains($$"""{"capability":"mcp","effect":"allow","match":[{{string.Join(',', tools)}}]}""");
    }

    /// <summary>The engine answers a switch to a profile it dropped as a success, and then runs without limits.</summary>
    [Test]
    [Arguments("shell")]
    [Arguments("fs_write")]
    [Arguments("outside")]
    [Arguments("inside")]
    [Arguments("unknown method")]
    public async Task A_review_whose_limits_are_not_in_force_is_never_prompted(string broken) {
        await using var fake = new FakeAcpAgent();
        fake.VendorMethod = (method, p) => {
            if (method != "_kiro/permissions/explain") return AnswerAsConfined(method, p);
            if (broken == "unknown method") return null;

            var capability = p!.Value.GetProperty("capability").GetString();
            var asked      = capability != "fs_read" ? capability : IsInside(p) ? "inside" : "outside";

            return asked == broken ? JsonElement.Parse("""{"effect":"ask"}""") : AnswerAsConfined(method, p);
        };

        var home    = CreateReviewerHome();
        var refused = await Assert.That(async () => await StartReviewAsync(fake)).Throws<InvalidOperationException>();

        await Assert.That(refused!.Message).StartsWith("kiro_reviewer_profile_not_applied:");
        await Assert.That(Directory.Exists(home)).IsFalse();
        await Assert.That(fake.ReceivedCalls.Select(c => c.Method)).DoesNotContain("session/prompt");
    }

    /// <summary>The engine starts a turn without the servers still connecting, and that turn could not report.</summary>
    [Test]
    public async Task A_review_is_prompted_only_once_its_result_channel_has_started() {
        await using var fake = new FakeAcpAgent();
        fake.VendorMethod = AnswerAsConfined;
        using var cts = new CancellationTokenSource(HangGuard);
        var run = fake.RunAsync(cts.Token);

        var launch = StartReviewAsync(fake, new(), cts.Token);
        await LimitsCheckedAsync(fake, launch, cts.Token);
        await ReportResultChannelAsync(fake, "connecting");

        await Task.WhenAny(launch, Task.Delay(300, cts.Token));
        await Assert.That(launch.IsCompleted).IsFalse();
        await Assert.That(fake.ReceivedCalls.Select(c => c.Method)).DoesNotContain("session/prompt");

        await ReportResultChannelAsync(fake, "connected");
        await (await launch.WaitAsync(HangGuard)).Runtime.DisposeAsync();

        await cts.CancelAsync();
        try { await run.WaitAsync(HangGuard); } catch (OperationCanceledException) { }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_review_whose_result_channel_never_starts_fails_with_the_reason(bool reported) {
        await using var fake = new FakeAcpAgent();
        fake.VendorMethod = AnswerAsConfined;
        using var cts = new CancellationTokenSource(HangGuard);
        var run  = fake.RunAsync(cts.Token);
        var time = new FakeTimeProvider();
        var home = CreateReviewerHome();

        var launch = StartReviewAsync(fake, new(), cts.Token, time);
        await LimitsCheckedAsync(fake, launch, cts.Token);

        if (reported) await ReportResultChannelAsync(fake, "failed");
        while (!reported && !launch.IsCompleted) {
            time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(10, cts.Token);
        }

        var failed = await Assert.That(async () => await launch.WaitAsync(HangGuard)).Throws<Exception>();
        await Assert.That(failed!.Message).Contains("kiro_reviewer_result_channel_unavailable:");
        await Assert.That(Directory.Exists(home)).IsFalse();
        await Assert.That(fake.ReceivedCalls.Select(c => c.Method)).DoesNotContain("session/prompt");

        await cts.CancelAsync();
        try { await run.WaitAsync(HangGuard); } catch (OperationCanceledException) { }
    }

    /// <summary>Nobody reads a reviewer's chat, so its round would wait for a result that cannot come.</summary>
    [Test]
    public async Task A_signed_out_reviewer_is_stopped_with_the_ways_to_sign_in() {
        await using var fake = new FakeAcpAgent();
        fake.VendorMethod = AnswerAsConfined;
        SignedOut(fake);
        using var cts = new CancellationTokenSource();
        var run = fake.RunAsync(cts.Token);

        var process = new FakeAcpProcess();
        var runtime = await LaunchReviewAsync(fake, process, cts.Token);
        await process.WaitForExitAsync().WaitAsync(HangGuard);
        await runtime.DisposeAsync();

        await Assert.That(runtime.Verdict!.Reason).StartsWith("kiro_reviewer_not_signed_in:");
        await Assert.That(runtime.Verdict!.Reason).Contains("KIRO_API_KEY");

        await cts.CancelAsync();
        try { await run.WaitAsync(HangGuard); } catch (OperationCanceledException) { }
    }

    [Test]
    public async Task The_advertised_version_is_that_of_the_agent_a_launch_would_run() {
        await Assert.That(((IHostedAgentRuntimeFactory)Factory(Config(), () => Engine)).AdvertisedCliVersion(_ => null)).IsEqualTo(Engine.Version);

        Tmp.CreateExecutable(Path.Combine("bin", OperatingSystem.IsWindows() ? "kiro-cli.exe" : "kiro-cli"), "");
        await Assert.That(((IHostedAgentRuntimeFactory)Factory(Config(), () => Engine)).AdvertisedCliVersion(_ => "3.13.0")).IsEqualTo("3.13.0");
    }

    bool IsInside(JsonElement? p) =>
        Path.GetFullPath(p!.Value.GetProperty("resource").GetString()!).StartsWith(Tmp.Path + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    JsonElement? AnswerAsConfined(string method, JsonElement? p) => method switch {
        "session/set_mode"           => JsonElement.Parse("{}"),
        "_kiro/permissions/explain"  => JsonElement.Parse(
            p!.Value.GetProperty("capability").GetString() == "fs_read" && IsInside(p) ? """{"effect":"allow"}""" : """{"effect":"deny"}"""),
        _                            => null,
    };

    static Task ReportResultChannelAsync(FakeAcpAgent fake, string status) {
        var channel = fake.ReceivedCalls.Single(c => c.Method == "session/new").Params!.Value.GetProperty("mcpServers")[0].GetProperty("name").GetString();

        return fake.WriteRawFrameAsync(JsonElement.Parse(
            $$$"""{"jsonrpc":"2.0","method":"_kiro/mcp/status","params":{"servers":[{"name":"{{{channel}}}","status":"{{{status}}}"}]}}"""), CancellationToken.None);
    }

    Task<HostedRuntimeStart> StartReviewAsync(FakeAcpAgent fake, FakeAcpProcess process, CancellationToken ct, TimeProvider? time = null) =>
        Factory(Config(), () => Engine, _ => (fake.ClientWriteStream, fake.ClientReadStream, process), time: time)
            .StartAsync(Ctx("review this", isReviewFlow: true), ct);

    /// <summary>The home a real spawn makes for the launch <see cref="Ctx"/> describes.</summary>
    string CreateReviewerHome() => KiroReviewerHome.Create(Daemons.Store.StateDirectory("test-daemon"), "epoch-1", "agent-1");

    static async Task LimitsCheckedAsync(FakeAcpAgent fake, Task launch, CancellationToken ct) {
        while (!launch.IsCompleted && fake.ReceivedCalls.Count(c => c.Method == "_kiro/permissions/explain") < 4) await Task.Delay(10, ct);
    }

    async Task<AcpHostedAgentRuntime> LaunchReviewAsync(FakeAcpAgent fake, FakeAcpProcess process, CancellationToken ct) {
        var launch = StartReviewAsync(fake, process, ct);
        await LimitsCheckedAsync(fake, launch, ct).WaitAsync(HangGuard, ct);
        if (!launch.IsCompleted) await ReportResultChannelAsync(fake, "connected");

        return (AcpHostedAgentRuntime)(await launch.WaitAsync(HangGuard, ct)).Runtime;
    }

    async Task StartReviewAsync(FakeAcpAgent fake) {
        using var cts = new CancellationTokenSource();
        var run = fake.RunAsync(cts.Token);

        try {
            var runtime = await LaunchReviewAsync(fake, new(), cts.Token);
            while ((await runtime.Envelopes.ReadAsync().AsTask().WaitAsync(HangGuard)).Kind != AcpEventKind.AssistantText) { }
            await runtime.TerminateAsync(HangGuard);
            await runtime.DisposeAsync();
        } finally {
            await cts.CancelAsync();
            try { await run.WaitAsync(HangGuard); } catch (OperationCanceledException) { }
        }
    }

    async Task<(FakeAcpAgent Fake, string Note)> RunTurnAsync(Func<KiroCrewEngine?>? findCrewEngine, string? model, Action<FakeAcpAgent> arrange) {
        await using var fake = new FakeAcpAgent();
        arrange(fake);
        using var cts = new CancellationTokenSource();
        var run = fake.RunAsync(cts.Token);

        var factory = Factory(Config(), findCrewEngine, _ => (fake.ClientWriteStream, fake.ClientReadStream, new FakeAcpProcess()));
        var start   = await factory.StartAsync(Ctx("hi", model), cts.Token).WaitAsync(HangGuard);

        AcpEventEnvelope note;
        do note = await ((AcpHostedAgentRuntime)start.Runtime).Envelopes.ReadAsync().AsTask().WaitAsync(HangGuard);
        while (note.Kind != AcpEventKind.SystemNote);

        await start.Runtime.DisposeAsync();
        await cts.CancelAsync();
        try { await run.WaitAsync(HangGuard); } catch (OperationCanceledException) { }

        return (fake, note.Text!);
    }

    static void SignedOut(FakeAcpAgent fake) =>
        fake.FailNextPrompt(-32000, "Sign in to Kiro to send a prompt.", """{"errorType":"SignInRequiredError","retryErrorType":"CLIENT_ERROR"}""");

    [Test]
    public async Task A_signed_out_crew_engine_tells_the_user_every_way_to_sign_in() {
        var (_, note) = await RunTurnAsync(() => Engine, null, SignedOut);

        await Assert.That(note).Contains("Kiro IDE");
        await Assert.That(note).Contains("KIRO_API_KEY");
        await Assert.That(note).Contains("kiro-cli login");
        await Assert.That(note).DoesNotContain("…");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Another_error_or_another_engine_keeps_the_agents_own_words(bool crewEngine) {
        var (_, note) = await RunTurnAsync(crewEngine ? () => Engine : null, null,
            crewEngine ? fake => fake.FailNextPrompt(-32000, "Out of credits.") : SignedOut);

        await Assert.That(note).EndsWith(crewEngine ? "Out of credits." : "Sign in to Kiro to send a prompt.");
    }

    /// <summary>An installed <c>kiro-cli</c> is run whatever Crew has. The two take a model differently: the engine
    /// has no <c>session/set_model</c>, which <c>kiro-cli</c> translates for it.</summary>
    [Test]
    [Arguments(false, "session/set_config_option", "value")]
    [Arguments(true, "session/set_model", "modelId")]
    public async Task A_model_pick_is_sent_the_way_the_agent_that_runs_takes_it(bool kiroCliInstalled, string method, string property) {
        if (kiroCliInstalled) Tmp.CreateExecutable(Path.Combine("bin", OperatingSystem.IsWindows() ? "kiro-cli.exe" : "kiro-cli"), "");

        var (fake, _) = await RunTurnAsync(() => Engine, "claude-x", fake => {
            fake.SetSessionNewResult(FakeAcpAgent.BuildSessionNewResult(FakeAcpAgent.FixedSessionId, "auto", [("auto", "Auto"), ("claude-x", "Claude X")]));
            SignedOut(fake);
        });

        var pick = fake.ReceivedCalls.Single(c => c.Method is "session/set_config_option" or "session/set_model");
        await Assert.That(pick.Method).IsEqualTo(method);
        await Assert.That(pick.Params!.Value.GetProperty(property).GetString()).IsEqualTo("claude-x");
    }

    /// <summary>The engine can answer <c>session/new</c> before it has fetched its models, and lists them in an update.</summary>
    [Test]
    public async Task A_model_pick_waits_for_a_list_that_follows_the_session() {
        var (fake, _) = await RunTurnAsync(() => Engine, "claude-x", fake => {
            fake.SetSessionNewResult(JsonElement.Parse($$"""{"sessionId":"{{FakeAcpAgent.FixedSessionId}}","configOptions":[]}"""));
            fake.UpdateAfterSessionNew = JsonElement.Parse("""
                {"sessionUpdate":"config_option_update","configOptions":[{"id":"model","type":"select","currentValue":"auto",
                 "options":[{"value":"auto","name":"Auto"},{"value":"claude-x","name":"Claude X"}]}]}
                """);
            SignedOut(fake);
        });

        var pick = fake.ReceivedCalls.Single(c => c.Method == "session/set_config_option");
        await Assert.That(pick.Params!.Value.GetProperty("value").GetString()).IsEqualTo("claude-x");
    }

    sealed class FakeAcpProcess : IAcpProcess {
        readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int  Pid       => 4242;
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
