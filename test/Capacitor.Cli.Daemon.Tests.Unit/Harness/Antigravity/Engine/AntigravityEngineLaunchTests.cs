using System.Diagnostics;
using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Harness.Antigravity;
using Capacitor.Cli.Daemon.Harness.Antigravity.Engine;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.Engine;

public class AntigravityEngineLaunchTests {
    static readonly AntigravityAppEngine Installed = new("/Applications/Antigravity.app/Contents/Resources/bin/language_server", "2.0.1");

    const string Catalog = """
        {"clientModelConfigs":[
          {"label":"Gemini 4 Carbon (Medium)","modelOrAlias":{"model":"M_CARBON_MEDIUM"}},
          {"label":"Gemini 4 Carbon (High)","modelOrAlias":{"model":"M_CARBON_HIGH"}},
          {"label":"Gemini 4 Carbon (Low)","modelOrAlias":{"model":"M_CARBON_LOW"}}],
         "defaultOverrideModelConfig":{"modelOrAlias":{"model":"M_CARBON_HIGH"}}}
        """;

    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }

    sealed record Start(AntigravityAppEngine Engine, string Home, int Port, string Csrf, IDictionary<string, string?> Env);

    /// <summary>One engine whose answers the test sets: signed in, a three-model catalog and every injected server
    /// listed with tools unless told otherwise.</summary>
    sealed class Rig : IAsyncDisposable {
        public readonly FakeTimeProvider  Time   = new();
        public readonly FakeEngineProcess Proc   = new();
        public readonly FakeEngineClient  Client = new();
        public readonly List<Start>       Starts = [];

        public AntigravityAppEngine? Engine = Installed;
        public int                   Finds;
        public bool                  SignedIn = true;
        public string                Models   = Catalog;
        public HomeSnapshot?         AtStart;

        /// <summary>Answers a call in place of the healthy engine when it returns non-null.</summary>
        public Func<string, Task<JsonElement>?>? Override;

        /// <summary>Runs as the engine is started on a home, before it serves anything.</summary>
        public Action<string>? OnStart;

        public Rig() =>
            Client.Handler = (method, _, _) => Override?.Invoke(method) ?? Task.FromResult(method switch {
                "GetAuthStatus"             => EngineFrames.Json(SignedIn ? """{"authResult":{"hasValidAuth":true}}""" : """{"authResult":{}}"""),
                "GetCascadeModelConfigData" => EngineFrames.Json(Models),
                "GetMcpServerStates"        => EngineFrames.Json("""{"states":[{"spec":{"serverName":"kcap-flow-result"},"tools":[{}]}]}"""),
                "StartCascade"              => EngineFrames.Json("""{"cascadeId":"cascade-new"}"""),
                "GetCascadeTrajectory"      => EngineFrames.Json("""{"numTotalSteps":1,"trajectory":{"trajectoryId":"traj-1"}}"""),
                _                           => EngineFrames.Json("{}")
            });

        public ValueTask DisposeAsync() => Proc.DisposeAsync();

        public AntigravityEngineRuntimeFactory Factory(DaemonConfig config) => new(
            config, NullLoggerFactory.Instance, Time,
            findEngine: () => {
                Finds++;

                return Engine;
            },
            startProcess: (engine, home, port, csrf, env) => {
                Starts.Add(new(engine, home, port, csrf, env));
                AtStart = HomeSnapshot.Of(home);
                OnStart?.Invoke(home);

                return Proc;
            },
            clientFor: (_, _) => Client,
            macHost: false);
    }

    /// <summary>The engine settings file as it stood when the engine was started: a reviewer that read it later
    /// would be too late.</summary>
    sealed record HomeSnapshot(string? Settings) {
        public static HomeSnapshot Of(string home) {
            var path = Path.Combine(home, ".gemini", "config", "config.json");

            return new(File.Exists(path) ? File.ReadAllText(path) : null);
        }
    }

    DaemonConfig Config() => new() {
        Name                                 = "test-daemon",
        DaemonEpoch                          = "epoch-1",
        Store                                = Daemons.Store,
        ConfigRoot                           = OperatorConfig,
        AntigravityUnattendedReviewerEnabled = true
    };

    static readonly ConfigRoot OperatorConfig = ConfigRoot.UnderHome("/tmp/kcap-antigravity-operator");

    static RuntimeStartContext Ctx(
            bool isReviewFlow = false, string? model = null, string? effort = null, string? resume = null,
            IReadOnlyList<AcpMcpServerSpec>? mcpServers = null, bool isReview = false) => new(
        AgentId: "agent-1", Vendor: "antigravity", SourceRepoPath: "/repo",
        Worktree: new WorktreeInfo(Path: "/abs/wt", Branch: "b", SourceRepo: "/repo"),
        Prompt: "do the work",
        Model: model, Effort: effort, Tools: null,
        IsReview: isReview, IsReviewFlow: isReviewFlow, Review: isReview ? new ReviewLaunchInfo("acme", "widgets", 42) : null,
        Cols: 80, Rows: 24,
        ServerUrl: "http://kcap.test", DaemonBridgeUrl: null, CapacitorPath: "/usr/local/bin/kcap",
        DaemonId: "daemon-1", DaemonEpoch: "epoch-1",
        RequiresBrokeredResultDelivery: isReviewFlow,
        FlowResultCapabilityUrl: "http://127.0.0.1:1234/0123456789abcdef0123456789abcdef",
        ResumeSessionId: resume,
        McpServers: mcpServers);

    /// <summary>Advances fake time until the launch settles, so the engine's settle delay and polls elapse.</summary>
    static async Task<T> Drive<T>(FakeTimeProvider time, Task<T> task) {
        var wall = Stopwatch.StartNew();

        while (!task.IsCompleted) {
            if (wall.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("The launch never settled.");

            time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Yield();
        }

        return await task;
    }

    static async Task<AntigravityEngineRuntime> Launch(Rig rig, DaemonConfig config, RuntimeStartContext ctx) {
        var start = await Drive(rig.Time, rig.Factory(config).StartAsync(ctx, CancellationToken.None));

        return (AntigravityEngineRuntime)start.Runtime;
    }

    static string RequestedModel(JsonElement send) =>
        send.GetProperty("cascadeConfig").GetProperty("plannerConfig").GetProperty("requestedModel").GetProperty("model").GetString()!;

    [Test]
    public async Task Hosted_launch_writes_turbo_config() {
        await using var rig = new Rig();
        await using var rt = await Launch(rig, Config(), Ctx());

        await Assert.That(rig.AtStart!.Settings)
            .IsEqualTo("""{"userSettings":{"permissionGrantsV2Migrated":true,"permissionPreset":"AGENT_PERMISSION_PRESET_TURBO"}}""");

        var start = rig.Starts.Single();
        await Assert.That(start.Home).StartsWith(AntigravityReviewerHome.RootFor(AntigravityHostedAgentRuntimeFactory.ReviewerStateDir(Config())));
        await Assert.That(File.Exists(Path.Combine(start.Home, ".gemini", "config", "mcp_config.json"))).IsTrue();
    }

    /// <summary>The engine lists only the reviewer's channel, so a launch that waited on kcap's own servers would fail.</summary>
    [Test]
    public async Task Hosted_launch_offers_kcaps_servers_without_waiting_for_them() {
        await using var rig = new Rig();
        await using var rt = await Launch(rig, Config(), Ctx());

        var config = await File.ReadAllTextAsync(Path.Combine(rig.Starts.Single().Home, ".gemini", "config", "mcp_config.json"));

        await Assert.That(config).Contains("\"kcap-sessions\"");
    }

    [Test]
    public async Task Hosted_launch_waits_for_a_server_its_caller_supplied() {
        await using var rig = new Rig();

        var ex = await Assert.ThrowsAsync<AppEngineLaunchException>(() => Launch(rig, Config(),
            Ctx(mcpServers: [new AcpMcpServerSpec("caller-supplied", "/bin/echo", ["hi"], null)])));

        await Assert.That(ex!.Message).Contains("did not list every MCP server");
    }

    /// <summary>A PR review has nothing to review with until its kcap-review loads.</summary>
    [Test]
    public async Task A_pr_review_waits_for_its_kcap_review() {
        await using var rig = new Rig();

        var ex = await Assert.ThrowsAsync<AppEngineLaunchException>(() => Launch(rig, Config(), Ctx(isReview: true)));

        await Assert.That(ex!.Message).Contains("did not list every MCP server");
    }

    [Test]
    public async Task Hosted_engine_reads_the_operators_kcap_config_and_daemons() {
        await using var rig = new Rig();
        await using var rt = await Launch(rig, Config(), Ctx());

        var env = rig.Starts.Single().Env;

        await Assert.That(env[ConfigRoot.ConfigDirEnvVar]).IsEqualTo(OperatorConfig.Directory);
        await Assert.That(env[DaemonStore.DaemonsDirEnvVar]).IsEqualTo(Daemons.Store.Directory);
        await Assert.That(env[HostedAgent.SkipVar]).IsEqualTo("1");
    }

    [Test]
    public async Task Reviewer_engine_keeps_its_config_root_inside_its_home() {
        await using var rig = new Rig();
        await using var rt = await Launch(rig, Config(), Ctx(isReviewFlow: true));

        var start = rig.Starts.Single();

        await Assert.That(start.Env[ConfigRoot.ConfigDirEnvVar]).IsEqualTo(ConfigRoot.UnderHome(start.Home).Directory);
    }

    [Test]
    public async Task Reviewer_launch_writes_request_review_and_allow_rules() {
        await using var rig = new Rig();
        await using var rt = await Launch(rig, Config(), Ctx(isReviewFlow: true));

        var allow = KcapMcpRegistry.ReservedResultChannelUnattendedSafeTools
            .Order(StringComparer.Ordinal)
            .Select(tool => $"\"{AntigravityReviewerPermissions.Rule(KcapMcpRegistry.ReservedResultChannelId, tool)}\"");

        await Assert.That(rig.AtStart!.Settings).IsEqualTo(
            "{\"userSettings\":{\"permissionGrantsV2Migrated\":true,\"permissionPreset\":\"AGENT_PERMISSION_PRESET_REQUEST_REVIEW\","
          + $"\"globalPermissionGrants\":{{\"allow\":[{string.Join(",", allow)}],\"deny\":[]}}}}}}");
        await Assert.That(rig.Client.CallCount("GetMcpServerStates")).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task Launch_environment_matches_the_agy_containment() {
        await using var rig = new Rig();
        await using var rt = await Launch(rig, Config(), Ctx());

        var start = rig.Starts.Single();
        await Assert.That(start.Env["HOME"]).IsEqualTo(start.Home);
        await Assert.That(start.Env["TMPDIR"]).IsEqualTo(AntigravityHostedAgentRuntimeFactory.TempDirIn(start.Home));
        await Assert.That(start.Env[HostedAgent.AgentIdVar]).IsEqualTo("agent-1");
        await Assert.That(start.Env["KCAP_DAEMON_ID"]).IsEqualTo("daemon-1");
        await Assert.That(start.Env["KCAP_DAEMON_EPOCH"]).IsEqualTo("epoch-1");
        await Assert.That(start.Env.TryGetValue("GEMINI_CLI_HOME", out var gemini) && gemini is not null).IsFalse();
        await Assert.That(start.Csrf.Length).IsGreaterThanOrEqualTo(32);
        await Assert.That(start.Port).IsGreaterThan(0);
    }

    [Test]
    public async Task First_prompt_is_sent_to_the_new_cascade_on_the_default_model() {
        await using var rig = new Rig();
        await using var rt = await Launch(rig, Config(), Ctx());

        var started = await rig.Client.NextCall("StartCascade");
        await Assert.That(started.GetProperty("workspaceUris")[0].GetString()).IsEqualTo(new Uri(Path.GetFullPath("/abs/wt")).AbsoluteUri);

        var sent = await rig.Client.NextCall("SendUserCascadeMessage");
        await Assert.That(sent.GetProperty("cascadeId").GetString()).IsEqualTo("cascade-new");
        await Assert.That(sent.GetProperty("items")[0].GetProperty("text").GetString()).IsEqualTo("do the work");
        await Assert.That(RequestedModel(sent)).IsEqualTo("M_CARBON_HIGH");
        await Assert.That((rt.AcpSessionId, rt.ResolvedModel)).IsEqualTo(("cascade-new", (string?)"gemini-4-carbon-high"));
    }

    /// <summary>A group chat's guest runs in the host's daemon-made tree, which the group owns: the cascade works
    /// there, and stopping the agent leaves the tree and its contents in place.</summary>
    [Test]
    public async Task A_shared_workspace_launches_in_the_tree_and_leaves_it_on_stop() {
        var tree = Directory.CreateTempSubdirectory("agy-engine-shared-");

        try {
            var marker = Path.Combine(tree.FullName, "work.txt");
            await File.WriteAllTextAsync(marker, "group work");

            await using var rig = new Rig();
            var rt = await Launch(rig, Config(), Ctx() with { Work = WorkLocation.Shared, Worktree = WorktreeInfo.Borrowed(tree.FullName) });

            var started = await rig.Client.NextCall("StartCascade");
            await Assert.That(started.GetProperty("workspaceUris")[0].GetString()).IsEqualTo(new Uri(tree.FullName).AbsoluteUri);

            await rt.DisposeAsync();

            await Assert.That(File.Exists(marker)).IsTrue();
        } finally {
            tree.Delete(recursive: true);
        }
    }

    /// <summary>The user's own checkout is refused: this runtime has no containment strategy for one.</summary>
    [Test]
    [Arguments(WorkLocation.BorrowedCwd)]
    [Arguments(WorkLocation.InPlace)]
    public async Task A_borrowed_workspace_is_refused(WorkLocation work) {
        await using var rig = new Rig();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await Launch(rig, Config(), Ctx() with { Work = work }));

        await Assert.That(ex!.Message).StartsWith("antigravity_reviewer_requires_owned_worktree");
        await Assert.That(rig.Starts).IsEmpty();
    }

    [Test]
    public async Task Requested_slug_and_effort_pick_the_variant() {
        await using var rig = new Rig();
        await using var rt = await Launch(rig, Config(), Ctx(model: "gemini-4-carbon-medium", effort: "low"));

        await Assert.That(RequestedModel(await rig.Client.NextCall("SendUserCascadeMessage"))).IsEqualTo("M_CARBON_LOW");
        await Assert.That(rt.ResolvedModel).IsEqualTo("gemini-4-carbon-low");
    }

    [Test]
    public async Task Unknown_slug_fails_with_valid_choices() {
        await using var rig    = new Rig();
        var config = Config();

        var failure = await Assert.ThrowsAsync<AppEngineLaunchException>(
            async () => await Launch(rig, config, Ctx(model: "gemini-9-ultra")));

        await Assert.That(failure!.Code).IsEqualTo("antigravity_app_engine_unknown_model");
        await Assert.That(failure.Message).Contains("gemini-9-ultra");
        await Assert.That(failure.Message).Contains("gemini-4-carbon-medium, gemini-4-carbon-high, gemini-4-carbon-low");
        await Assert.That(rig.Proc.Terminations).IsEqualTo(1);
        await Assert.That(Directory.Exists(rig.Starts.Single().Home)).IsFalse();
    }

    /// <summary>A never-signed-in app must fail on the first auth answer, not after the startup deadline.</summary>
    [Test]
    public async Task Not_signed_in_fails_fast() {
        await using var rig = new Rig { SignedIn = false };
        var t0  = rig.Time.GetUtcNow();

        var failure = await Assert.ThrowsAsync<AppEngineLaunchException>(async () => await Launch(rig, Config(), Ctx()));

        await Assert.That(failure!.Code).IsEqualTo("antigravity_app_engine_auth_unavailable");
        await Assert.That(failure.Message).Contains("sign in");
        await Assert.That(rig.Time.GetUtcNow() - t0).IsLessThan(TimeSpan.FromSeconds(5));
        await Assert.That(rig.Proc.Terminations).IsEqualTo(1);
        await Assert.That(Directory.Exists(rig.Starts.Single().Home)).IsFalse();
    }

    /// <summary>A failed launch whose engine was not confirmed gone leaves its home to the boot sweep: the engine may
    /// still be writing into it.</summary>
    [Test]
    public async Task A_failed_launch_whose_engine_survives_leaves_the_home() {
        await using var rig = new Rig { SignedIn = false };
        rig.Proc.SurvivesTerminate = true;

        await Assert.ThrowsAsync<AppEngineLaunchException>(async () => await Launch(rig, Config(), Ctx()));

        await Assert.That(Directory.Exists(rig.Starts.Single().Home)).IsTrue();
    }

    /// <summary>The app updating or vanishing while an agent runs must not reach that agent: its engine was resolved once.</summary>
    [Test]
    public async Task Engine_path_captured_at_launch() {
        await using var rig = new Rig();
        await using var rt = await Launch(rig, Config(), Ctx());

        await Assert.That(rig.Finds).IsEqualTo(1);
        await Assert.That(rig.Starts.Single().Engine).IsEqualTo(Installed);

        rig.Engine = new AntigravityAppEngine("/Applications/Antigravity 2.app/Contents/Resources/bin/language_server", "2.1.0");
        var stream = await rig.Client.NextSubscription();
        await rig.Client.NextCall("SendUserCascadeMessage");
        stream.TryWrite(EngineFrames.Status("RUNNING"));
        stream.TryWrite(EngineFrames.Status("IDLE"));
        await rt.SendUserInputAsync("second");

        var second = await rig.Client.NextCall("SendUserCascadeMessage");
        await Assert.That(second.GetProperty("items")[0].GetProperty("text").GetString()).IsEqualTo("second");
        await Assert.That(rig.Finds).IsEqualTo(1);
        await Assert.That(rig.Proc.Terminations).IsEqualTo(0);
    }

    /// <summary>The engine keeps a cascade under the agent's home, so a resume starts the engine on the home the agent
    /// left, checks the engine can load the cascade, and continues it instead of starting a new one.</summary>
    [Test]
    public async Task A_resume_reopens_the_cascade_in_the_home_the_agent_left() {
        await using var rig = new Rig();
        var factory = rig.Factory(Config());
        await Assert.That(factory.SupportsRestartResume(AntigravityEngineRuntime.Transport)).IsTrue();
        await Assert.That(factory.ResumesIdleWithoutPrompt(AntigravityEngineRuntime.Transport)).IsTrue();

        var first = await Launch(rig, Config(), Ctx());
        await rig.Client.NextSubscription();
        await first.DisposeAsync();
        var home = rig.Starts[0].Home;
        File.WriteAllText(Path.Combine(home, ".gemini", "cascade.db"), "history");
        rig.Proc.HasExited = false;

        await using var rt = await Launch(rig, Config(), Ctx(resume: "cascade-old"));

        await Assert.That(rig.Starts[1].Home).IsEqualTo(home);
        await Assert.That(File.ReadAllText(Path.Combine(home, ".gemini", "cascade.db"))).IsEqualTo("history");
        await Assert.That(rig.Client.CallCount("StartCascade")).IsEqualTo(1);
        await Assert.That((await rig.Client.NextCall("GetCascadeTrajectory")).GetProperty("cascadeId").GetString()).IsEqualTo("cascade-old");
        await Assert.That(rt.AcpSessionId).IsEqualTo("cascade-old");
        await Assert.That(rt.Reopened).IsTrue();

        // The reopened trajectory's one step is history; the step after it is the resume's own.
        var stream = await rig.Client.NextSubscription();
        stream.TryWrite(EngineFrames.Planner(0, "old answer"));
        stream.TryWrite(EngineFrames.Planner(1, "new answer"));

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var texts = new List<string?>();
        while (texts.LastOrDefault() != "new answer") texts.Add((await rt.Envelopes.ReadAsync(guard.Token)).Text);
        await Assert.That(texts).DoesNotContain("old answer");
    }

    /// <summary>The engine writes into the agent's home from the moment it starts, so the home is in use before then:
    /// an agent ended meanwhile leaves it to the boot sweep rather than deleting it under the engine.</summary>
    [Test]
    public async Task The_home_is_in_use_before_the_engine_starts_on_it() {
        await using var rig = new Rig();
        var stateDir = AntigravityHostedAgentRuntimeFactory.ReviewerStateDir(Config());
        rig.OnStart = _ => AntigravityAgentHome.Release(stateDir, "agent-1", NullLogger.Instance);

        await using var rt = await Launch(rig, Config(), Ctx());

        await Assert.That(Directory.Exists(rig.Starts.Single().Home)).IsTrue();
    }

    /// <summary>A cascade the engine cannot load, whether it refuses it or answers in a shape that is not a
    /// trajectory, fails the resume with its own code, so the orchestrator continues the agent under a new id; the
    /// home stays, since the agent's ledger entry still names it.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_resume_the_engine_cannot_load_fails_coded_and_keeps_the_home(bool unexpectedShape) {
        await using var rig = new Rig {
            Override = method => method != "GetCascadeTrajectory" ? null
                : unexpectedShape ? Task.FromResult(EngineFrames.Json("[]"))
                : Task.FromException<JsonElement>(new LanguageServerRpcException("GetCascadeTrajectory", 404, "trajectory not found"))
        };
        var stateDir = AntigravityHostedAgentRuntimeFactory.ReviewerStateDir(Config());
        var home     = AntigravityReviewerHome.CreateAt(stateDir, AntigravityAgentHome.PathFor(stateDir, "agent-1"), [], false, reuse: false);

        var failure = await Assert.ThrowsAsync<AppEngineLaunchException>(async () => await Launch(rig, Config(), Ctx(resume: "cascade-old")));

        await Assert.That(failure!.Code).IsEqualTo("antigravity_app_engine_resume_unavailable");
        await Assert.That(failure.Details).Contains("cascade=cascade-old");
        await Assert.That(rig.Client.CallCount("StartCascade")).IsEqualTo(0);
        await Assert.That(rig.Proc.Terminations).IsEqualTo(1);
        await Assert.That(Directory.Exists(home)).IsTrue();
    }

    [Test]
    public async Task A_cascade_the_engine_refuses_fails_as_unsupported_with_details() {
        await using var rig = new Rig {
            Override = method => method == "StartCascade"
                ? Task.FromException<JsonElement>(new LanguageServerRpcException("StartCascade", 404, "trajectory not found"))
                : null
        };

        var failure = await Assert.ThrowsAsync<AppEngineLaunchException>(async () => await Launch(rig, Config(), Ctx()));

        await Assert.That(failure!.Code).IsEqualTo("antigravity_app_engine_unsupported");
        await Assert.That(failure.Details).Contains("App version: 2.0.1; method=StartCascade; status=404; body=trajectory not found");
        await Assert.That(rig.Proc.Terminations).IsEqualTo(1);
        await Assert.That(Directory.Exists(rig.Starts.Single().Home)).IsFalse();
    }

    /// <summary>Ready means the catalog was non-empty once; a later empty read must not surface as an index fault.</summary>
    [Test]
    public async Task A_catalog_emptied_after_startup_fails_as_unsupported() {
        var reads = 0;
        await using var rig = new Rig {
            Override = method => method == "GetCascadeModelConfigData" && ++reads > 1
                ? Task.FromResult(EngineFrames.Json("{}"))
                : null
        };

        var failure = await Assert.ThrowsAsync<AppEngineLaunchException>(async () => await Launch(rig, Config(), Ctx()));

        await Assert.That(failure!.Code).IsEqualTo("antigravity_app_engine_unsupported");
        await Assert.That(failure.Details).Contains("method=GetCascadeModelConfigData; the model catalog was empty");
        await Assert.That(rig.Proc.Terminations).IsEqualTo(1);
    }

    /// <summary>With no model requested the engine's own default runs; a default its catalog does not offer fails the
    /// launch rather than running another model in its place.</summary>
    [Test]
    public async Task A_default_the_catalog_does_not_offer_fails_as_unsupported() {
        var reads = 0;
        await using var rig = new Rig {
            Override = method => method == "GetCascadeModelConfigData" && ++reads > 1
                ? Task.FromResult(EngineFrames.Json(Catalog.Replace("\"model\":\"M_CARBON_HIGH\"}}}", "\"model\":\"M_ELSEWHERE\"}}}")))
                : null
        };

        var failure = await Assert.ThrowsAsync<AppEngineLaunchException>(async () => await Launch(rig, Config(), Ctx()));

        await Assert.That(failure!.Code).IsEqualTo("antigravity_app_engine_unsupported");
        await Assert.That(failure.Details).Contains("the default model M_ELSEWHERE is not in the catalog");
    }

    [Test]
    public async Task Launch_waits_for_the_configured_timeout() {
        await using var rig = new Rig {
            Override = method => method == "GetStatus" ? Task.FromException<JsonElement>(new HttpRequestException("refused")) : null
        };
        var config = Config();
        config.AntigravityReviewerLaunchTimeoutSeconds = 5;
        var t0 = rig.Time.GetUtcNow();

        var failure = await Assert.ThrowsAsync<AppEngineLaunchException>(async () => await Launch(rig, config, Ctx()));

        var waited = rig.Time.GetUtcNow() - t0;
        await Assert.That(failure!.Details).Contains("method=GetStatus");
        await Assert.That(waited >= TimeSpan.FromSeconds(5) && waited < TimeSpan.FromSeconds(10)).IsTrue();
    }

    [Test]
    public async Task Missing_engine_is_refused_before_anything_starts() {
        await using var rig = new Rig { Engine = null };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Launch(rig, Config(), Ctx()));

        await Assert.That(failure!.Message).StartsWith("antigravity_app_engine_missing");
        await Assert.That(rig.Starts).IsEmpty();
    }

    [Test]
    public async Task Probe_lists_the_catalog_as_agy_slugs_and_stops_the_engine() {
        await using var rig = new Rig();

        var models = await Drive(rig.Time, rig.Factory(Config()).ProbeModelsAsync(CancellationToken.None));

        await Assert.That(models!.Select(m => (m.Value, m.Label))).IsEquivalentTo([
            ("gemini-4-carbon-medium", "Gemini 4 Carbon (Medium)"),
            ("gemini-4-carbon-high", "Gemini 4 Carbon (High)"),
            ("gemini-4-carbon-low", "Gemini 4 Carbon (Low)")
        ]);
        await Assert.That(rig.Starts.Single().Home)
            .StartsWith(CliModelListProbe.DirectoryFor(AntigravityHostedAgentRuntimeFactory.ReviewerStateDir(Config()), "antigravity"));
        await Assert.That(rig.Proc.Terminations).IsEqualTo(1);

        if (!OperatingSystem.IsWindows())
            await Assert.That(File.GetUnixFileMode(rig.Starts.Single().Home))
                .IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Test]
    public async Task A_probe_home_that_cannot_be_created_reports_no_models() {
        await using var rig = new Rig();
        var config = Config();
        config.Name = "probe-io-daemon";
        var probeDir = CliModelListProbe.DirectoryFor(AntigravityHostedAgentRuntimeFactory.ReviewerStateDir(config), "antigravity");
        Directory.CreateDirectory(probeDir);
        var blocker = Path.Combine(probeDir, "engine-home");
        await File.WriteAllTextAsync(blocker, "a file where the probe home goes");

        try {
            var models = await Drive(rig.Time, rig.Factory(config).ProbeModelsAsync(CancellationToken.None));

            await Assert.That(models).IsNull();
            await Assert.That(rig.Starts).IsEmpty();
        } finally {
            File.Delete(blocker);
        }
    }

    [Test]
    public async Task A_probe_in_flight_turns_a_second_probe_away() {
        await using var rig = new Rig();
        var factory = rig.Factory(Config());

        var first  = factory.ProbeModelsAsync(CancellationToken.None);
        var second = await Drive(rig.Time, factory.ProbeModelsAsync(CancellationToken.None));

        await Assert.That(second).IsNull();
        await Assert.That(rig.Starts.Count).IsEqualTo(1);
        await Assert.That(await Drive(rig.Time, first)).IsNotNull();

        await Drive(rig.Time, factory.ProbeModelsAsync(CancellationToken.None));
        await Assert.That(rig.Starts.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Reviewer_support_follows_consent() {
        var config = Config();
        await using var rig    = new Rig();

        await Assert.That(rig.Factory(config).DescribeUnattendedSupport().Supported).IsTrue();

        config.AntigravityUnattendedReviewerEnabled = false;
        var withheld = rig.Factory(config).DescribeUnattendedSupport();
        await Assert.That((withheld.Supported, withheld.WithheldReason!.StartsWith("antigravity_unattended_reviewer_disabled")))
            .IsEqualTo((false, true));
    }
}
