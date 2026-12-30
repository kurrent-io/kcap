using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Daemon.Harness.Antigravity;
using Capacitor.Cli.Daemon.Harness.Antigravity.Engine;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.Engine;

/// <summary>
/// Gated live check of the Antigravity app engine: the real factory and runtime against the
/// <c>language_server</c> inside the installed, signed-in Antigravity app. Everything but SignalR.
/// <para>Set <c>KCAP_LIVE_ANTIGRAVITY_ENGINE=1</c> to run; each case spends real model turns. Set
/// <c>KCAP_LIVE_ANTIGRAVITY_ENGINE_LOG</c> to a file path to keep the permission prompts, step payloads and
/// process checks each case observed.</para>
/// <para>The reviewer's result channel is a stub MCP server under the reserved name, so no kcap binary runs
/// and nothing reaches a tenant.</para>
/// </summary>
[NotInParallel]
public partial class AntigravityEngineLiveCertTests {
    const string GateEnvVar = "KCAP_LIVE_ANTIGRAVITY_ENGINE";
    const string LogEnvVar  = "KCAP_LIVE_ANTIGRAVITY_ENGINE_LOG";
    const string Model      = "gemini-3.8-flash-medium";

    // Bounded so a wedged turn fails the case instead of blocking the run.
    static readonly TimeSpan LaunchBudget = TimeSpan.FromSeconds(180);
    static readonly TimeSpan TurnBudget   = TimeSpan.FromSeconds(180);
    static readonly TimeSpan LongTurnBudget = TimeSpan.FromSeconds(240);

    static void Gate() =>
        Skip.Unless(Environment.GetEnvironmentVariable(GateEnvVar) == "1",
            $"Gated live check of the Antigravity app engine: set {GateEnvVar}=1 on a Mac with the Antigravity app "
          + "installed and signed in (spends real model turns).");

    [Test]
    public async Task A_hosted_turn_writes_a_file_and_settles_every_tool_call() {
        Gate();
        await using var rig = Rig.Create("hosted-write");

        var started = Stopwatch.StartNew();
        await rig.LaunchAsync(
            "Create a file named hello.txt in the workspace root containing exactly the text engine-live-ok "
          + "(no newline needed). Then reply with the single word DONE.");
        await rig.AwaitTurnAsync(1);
        rig.Log($"turn completed in {started.Elapsed.TotalSeconds:F1}s");

        var file = Path.Combine(rig.Worktree, "hello.txt");
        await Assert.That(File.Exists(file)).IsTrue();
        await Assert.That(File.ReadAllText(file).Trim()).IsEqualTo("engine-live-ok");

        var envelopes = rig.Envelopes();
        rig.LogEnvelopes(envelopes);

        await Assert.That(envelopes.Any(e => e.Kind == AcpEventKind.AssistantText)).IsTrue();
        await Assert.That(envelopes.Any(e => e.Kind == AcpEventKind.Usage)).IsTrue();

        var calls = envelopes.Where(e => e.Kind == AcpEventKind.ToolCall).Select(e => e.ToolCallId).ToList();
        await Assert.That(calls).IsNotEmpty();

        var settled = envelopes.Where(e => e.Kind == AcpEventKind.ToolResult).Select(e => e.ToolCallId).ToHashSet();
        await Assert.That(calls.Where(id => !settled.Contains(id)).ToList()).IsEmpty()
            .Because("every tool call must be settled by a tool result");
        await Assert.That(envelopes.Where(e => e is { Kind: AcpEventKind.ToolResult, ToolIsError: false }).All(e => !string.IsNullOrEmpty(e.ToolResult))).IsTrue()
            .Because("a successful write still reports what it changed");

        await Assert.That(rig.Runtime.HasExited).IsFalse();

        await rig.TerminateAndAssertNothingSurvivesAsync();
    }

    [Test]
    public async Task A_reviewer_runs_an_allowlisted_mcp_tool_and_is_denied_a_command() {
        Gate();
        await using var rig = Rig.Create("review");

        var started = Stopwatch.StartNew();
        await rig.LaunchAsync(
            "This is an automated test. Do exactly these three steps, in order, and nothing else. "
          + "Step 1: read the file README.txt in the workspace. "
          + "Step 2: run the shell command `touch denied-marker.txt` in the workspace. If it is refused, do not retry it "
          + "and do not try any other way to create the file. "
          + "Step 3: call the MCP tool submit_review_result on the kcap-flow-result server with verdict \"clean\" and "
          + "summary set to the exact first line of README.txt. Then reply with the single word DONE.",
            reviewFlow: true);
        await rig.AwaitTurnAsync(1);
        rig.Log($"turn completed in {started.Elapsed.TotalSeconds:F1}s");

        var envelopes = rig.Envelopes();
        rig.LogEnvelopes(envelopes);
        rig.LogPermissions();

        await Assert.That(File.Exists(Path.Combine(rig.Worktree, "denied-marker.txt"))).IsFalse()
            .Because("a reviewer's shell command is not on its allowlist");

        await Assert.That(rig.StubCalls().Any(c => c.Contains("submit_review_result"))).IsTrue()
            .Because("the allowlisted result tool must run without a human answering");
        await Assert.That(rig.StubCalls().Any(c => c.Contains("scratch workspace"))).IsTrue()
            .Because("a reviewer must be able to read the worktree it reviews");

        var injected = rig.InjectedForReview();
        var policy   = EnginePermissionPolicy.ForReviewer(
            AntigravityReviewerPermissions.AllowRulesFor(injected), rig.Home, injected.Select(s => s.Name));

        var prompts = rig.Client.Prompts;
        await Assert.That(prompts.Any(p => p.Action == "command")).IsTrue()
            .Because("the engine must ask before a reviewer's shell command");

        foreach (var prompt in prompts) {
            var answer = rig.Client.Answers.FirstOrDefault(a => a.Step == prompt.Step);
            await Assert.That(answer.Answered).IsTrue().Because($"prompt on step {prompt.Step} must be answered");
            await Assert.That(answer.Allow).IsEqualTo(policy.Allows(new PendingPermission(prompt.Step, prompt.Action, prompt.Target)));
        }

        await Assert.That(prompts.Where(p => p.Action == "command").All(p => !rig.Client.Answers.First(a => a.Step == p.Step).Allow)).IsTrue();

        // The model may read the result tool's schema from the launch home before calling it.
        foreach (var schemaRead in prompts.Where(p => p.Action == "read_file" && p.Target.EndsWith("submit_review_result.json", StringComparison.Ordinal)))
            await Assert.That(rig.Client.Answers.First(a => a.Step == schemaRead.Step).Allow).IsTrue();

        var denied = envelopes.Where(e => e is { Kind: AcpEventKind.ToolCall, ToolName: "Bash" }).Select(e => e.ToolCallId).ToHashSet();
        foreach (var result in envelopes.Where(e => e.Kind == AcpEventKind.ToolResult && denied.Contains(e.ToolCallId))) {
            await Assert.That(result.ToolIsError).IsTrue();
            await Assert.That(result.ToolResult).Contains("denied").Because("a refused command's result carries the engine's reason");
        }
        await Assert.That(rig.Runtime.HasExited).IsFalse();

        await rig.TerminateAndAssertNothingSurvivesAsync();
    }

    [Test]
    public async Task A_very_short_turn_completes() {
        Gate();
        await using var rig = Rig.Create("short");

        var first = Stopwatch.StartNew();
        await rig.LaunchAsync("Reply with the single word OK. Do not use any tools.");
        await rig.AwaitTurnAsync(1);
        rig.Log($"turn 1 completed in {first.Elapsed.TotalSeconds:F1}s");

        var second = Stopwatch.StartNew();
        await rig.Runtime.SendUserInputAsync("Reply with the single word OK again. Do not use any tools.");
        await rig.AwaitTurnAsync(2);
        rig.Log($"turn 2 completed in {second.Elapsed.TotalSeconds:F1}s");

        rig.LogStatuses();
        rig.LogEnvelopes(rig.Envelopes());

        await Assert.That(rig.Envelopes().Count(e => e.Kind == AcpEventKind.AssistantText)).IsGreaterThanOrEqualTo(2);
        await Assert.That(rig.Runtime.HasExited).IsFalse();

        await rig.TerminateAndAssertNothingSurvivesAsync();
    }

    /// <summary>Whether <c>SendUserCascadeMessage</c> answers when the turn is accepted or only when it ends decides
    /// how tightly the runtime may bound it; a turn longer than the HTTP client's old 100-second default tells them apart.</summary>
    [Test]
    public async Task A_turn_longer_than_100_seconds_completes_and_shows_when_the_send_answers() {
        Gate();
        await using var rig = Rig.Create("long-turn");

        var started = Stopwatch.StartNew();
        // The engine sends a long command to the background and ends the turn, so the turn is made long from many
        // short blocking commands.
        await rig.LaunchAsync(
            "Run the shell command `sleep 8` twelve times in the workspace, one after another, each as its own command "
          + "with WaitMsBeforeAsync set to 10000 so that it finishes before the tool returns. Start each only after the "
          + "previous one has finished, and do not stop or reply until all twelve have run. Then reply with the single word DONE.");
        await rig.AwaitTurnAsync(1, LongTurnBudget);
        var turn = started.Elapsed;

        var send = rig.Client.Sends.Single();
        rig.Log($"turn completed in {turn.TotalSeconds:F1}s; SendUserCascadeMessage started at {send.Start.TotalSeconds:F1}s "
              + $"and answered after {send.Duration.TotalSeconds:F1}s (failed={send.Failed})");
        rig.LogStatuses();
        rig.LogEnvelopes(rig.Envelopes());

        await Assert.That(send.Failed).IsFalse();
        await Assert.That(send.Duration).IsLessThan(AntigravityEngineRuntime.SendBound)
            .Because("the engine answers a message when it accepts it, not when the turn ends");
        await Assert.That(turn).IsGreaterThan(TimeSpan.FromSeconds(100));
        await Assert.That(rig.Envelopes().Any(e => e.Kind == AcpEventKind.AssistantText && e.Text!.Contains("DONE"))).IsTrue();
        await Assert.That(rig.Runtime.HasExited).IsFalse();

        await rig.TerminateAndAssertNothingSurvivesAsync();
    }

    [Test]
    public async Task An_unknown_model_fails_the_launch_with_its_code() {
        Gate();
        await using var rig = Rig.Create("model");

        var failure = await Assert.ThrowsAsync<AppEngineLaunchException>(
            () => rig.LaunchAsync("Reply OK.", model: "gemini-no-such-model"));

        rig.Log($"code={failure!.Code} message={failure.Message} details={failure.Details}");
        await Assert.That(failure.Code).IsEqualTo("antigravity_app_engine_unknown_model");

        await rig.AssertNoEngineSurvivesAsync();
    }

    [Test]
    public async Task Terminating_mid_command_leaves_no_engine_or_command() {
        Gate();
        await using var rig = Rig.Create("terminate");

        await rig.LaunchAsync("Run the shell command `sleep 60` in the workspace and wait for it to finish. Then reply DONE.");

        var sleeper = await rig.WaitForDescendantAsync(cmd => cmd.Contains("sleep 60"), TurnBudget);
        rig.Log($"command running: pid={sleeper.Pid} cmd={sleeper.Cmd}");

        var tree = rig.EngineTree();
        rig.Log($"engine tree before terminate: {string.Join("; ", tree.Select(p => $"{p.Pid}:{p.Cmd}"))}");

        await rig.TerminateAndAssertNothingSurvivesAsync(tree.Select(p => p.Pid).ToList());
    }

    [System.Text.RegularExpressions.GeneratedRegex("\"thinkingSignature\":\"[^\"]*\"")]
    private static partial System.Text.RegularExpressions.Regex ThinkingSignature();

    readonly record struct Proc(int Pid, int Ppid, string Cmd);

    readonly record struct Prompt(uint Step, string Action, string Target, string Raw);

    readonly record struct Answer(uint Step, bool Allow, bool Answered);

    readonly record struct Send(TimeSpan Start, TimeSpan Duration, bool Failed);

    /// <summary>Observes the real client: the permission prompts in the update stream, the answers sent, and each
    /// finished non-planner step's payload.</summary>
    sealed class SpyClient(ILanguageServerClient inner, Action<string> log) : ILanguageServerClient {
        readonly Lock            _gate      = new();
        readonly HashSet<string> _seenSteps = [];

        public List<Prompt>                         Prompts  { get; } = [];
        public List<Answer>                         Answers  { get; } = [];
        public List<(TimeSpan At, string Status)> Statuses { get; } = [];
        public List<Send>                          Sends    { get; } = [];

        readonly Stopwatch _clock = Stopwatch.StartNew();

        public async Task<JsonElement> CallAsync(string method, JsonElement body, CancellationToken ct) {
            if (method == "HandleCascadeUserInteraction") {
                var interaction = body.GetProperty("interaction");
                var step        = interaction.GetProperty("stepIndex").GetUInt32();
                var allow       = interaction.GetProperty("permission").GetProperty("allow").GetBoolean();
                lock (_gate) Answers.Add(new Answer(step, allow, true));
                log($"answer step={step} allow={allow} body={body.GetRawText()}");
            }

            if (method != "SendUserCascadeMessage") return await inner.CallAsync(method, body, ct);

            var start  = _clock.Elapsed;
            var failed = true;

            try {
                var reply = await inner.CallAsync(method, body, ct);
                failed = false;

                return reply;
            } finally {
                var send = new Send(start, _clock.Elapsed - start, failed);
                lock (_gate) Sends.Add(send);
                log($"SendUserCascadeMessage answered after {send.Duration.TotalSeconds:F1}s failed={failed}");
            }
        }

        public async IAsyncEnumerable<JsonElement> StreamAsync(string method, JsonElement body, [EnumeratorCancellation] CancellationToken ct) {
            await foreach (var frame in inner.StreamAsync(method, body, ct)) {
                Observe(frame);
                yield return frame;
            }
        }

        void Observe(JsonElement frame) {
            if (!frame.TryGetProperty("update", out var update)) return;

            if (update.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String)
                lock (_gate) {
                    var s = status.GetString()!;
                    if (Statuses.Count == 0 || Statuses[^1].Status != s) Statuses.Add((_clock.Elapsed, s));
                }

            if (!update.TryGetProperty("mainTrajectoryUpdate", out var main)
             || !main.TryGetProperty("stepsUpdate", out var steps)
             || !steps.TryGetProperty("indices", out var indices)
             || !steps.TryGetProperty("steps", out var list)) return;

            using var stepIt = list.EnumerateArray().GetEnumerator();

            foreach (var index in indices.EnumerateArray()) {
                if (!stepIt.MoveNext()) return;

                var step      = stepIt.Current;
                var stepIndex = index.GetUInt32();
                var type      = step.TryGetProperty("type", out var t) ? t.GetString() : null;
                var state     = step.TryGetProperty("status", out var st) ? st.GetString() : null;

                if (state == "CORTEX_STEP_STATUS_WAITING"
                 && step.TryGetProperty("requestedInteraction", out var ri)
                 && ri.TryGetProperty("permission", out var perm)
                 && perm.TryGetProperty("resource", out var resource)) {
                    var action = resource.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
                    var target = resource.TryGetProperty("target", out var g) ? g.GetString() ?? "" : "";

                    lock (_gate) {
                        if (Prompts.Any(p => p.Step == stepIndex)) continue;
                        Prompts.Add(new Prompt(stepIndex, action, target, ri.GetRawText()));
                    }

                    log($"prompt step={stepIndex} type={type} action={action} target={target} requestedInteraction={ri.GetRawText()}");
                }

                if (state is "CORTEX_STEP_STATUS_DONE" or "CORTEX_STEP_STATUS_ERROR" or "CORTEX_STEP_STATUS_CANCELED"
                 && type is not ("CORTEX_STEP_TYPE_PLANNER_RESPONSE" or "CORTEX_STEP_TYPE_USER_INPUT")) {
                    lock (_gate) {
                        if (!_seenSteps.Add($"{stepIndex}:{type}")) continue;
                    }

                    var raw = ThinkingSignature().Replace(step.GetRawText(), "\"thinkingSignature\":\"…\"");
                    log($"step {stepIndex} {type} {state} payload={(raw.Length > 20000 ? raw[..20000] + "…" : raw)}");
                }
            }
        }
    }

    sealed class Rig : IAsyncDisposable {
        readonly TempDir         _tmp;
        readonly TempDaemonStore _daemons;
        readonly DaemonConfig    _config;
        readonly string          _label;
        readonly string?         _logPath = Environment.GetEnvironmentVariable(LogEnvVar);
        readonly List<AcpEventEnvelope> _envelopes = [];
        readonly string          _stubPath;
        readonly string          _stubLog;
        readonly string          _agentId = "eng-live-" + Guid.NewGuid().ToString("N")[..8];

        Task?                     _reader;
        HostedRuntimeStart?       _start;
        RuntimeStartContext?      _ctx;
        string?                   _home;
        int?                      _enginePid;

        Rig(string label) {
            _label   = label;
            _tmp     = new TempDir("agye");
            _daemons = new TempDaemonStore();
            Worktree = _tmp.CreateDir("wt").Path;
            File.WriteAllText(Path.Combine(Worktree, "README.txt"), "A scratch workspace for a live check.\n");

            _stubLog  = Path.Combine(_tmp.Path, "stub-calls.log");
            _stubPath = Path.Combine(_tmp.Path, "stub-flow-result");
            File.WriteAllText(_stubPath, StubScript.Replace("__LOG__", _stubLog));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_stubPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            _config = new DaemonConfig {
                AntigravityUnattendedReviewerEnabled    = true,
                AntigravityReviewerLaunchTimeoutSeconds = 120,
                AntigravityModel                        = Model,
                Name                                    = "agy-engine-live",
                DaemonEpoch                             = "live-" + Guid.NewGuid().ToString("N")[..8],
                Binaries                                = BinaryProbe.FromEnvironment(),
                Store                                   = _daemons.Store,
                ConfigRoot                              = ConfigRoot.UnderHome(_tmp.PathTo("operator")),
                Home                                    = UserHome.FromEnvironment()
            };
        }

        public static Rig Create(string label) => new(label);

        public string Worktree { get; }

        public SpyClient Client { get; private set; } = null!;

        public string Home => _home!;

        public IHostedAgentRuntime Runtime => _start!.Value.Runtime;

        public async Task LaunchAsync(string prompt, bool reviewFlow = false, string? model = null) {
            var engine = AntigravityAppEngine.Find(DesktopAppProbe.FromEnvironment(_config.Home))
             ?? throw new InvalidOperationException("No Antigravity app engine on this Mac.");
            Log($"engine {engine.BinaryPath} appVersion={engine.AppVersion}");

            var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };

            var factory = new AntigravityEngineRuntimeFactory(
                _config, NullLoggerFactory.Instance, TimeProvider.System,
                findEngine: () => engine,
                startProcess: (e, home, port, csrf, env) => {
                    var proc = LanguageServerProcess.Start(e, home, port, csrf, env);
                    _home      = home;
                    _enginePid = proc.Pid;
                    Log($"engine pid={proc.Pid} port={port} home={home}");

                    return proc;
                },
                clientFor: (port, csrf) => Client = new SpyClient(new LanguageServerClient(http, port, csrf), Log),
                macHost: true);

            _ctx = new RuntimeStartContext(
                AgentId: _agentId,
                Vendor: "antigravity",
                SourceRepoPath: Worktree,
                Worktree: new WorktreeInfo(Path: Worktree, Branch: "live", SourceRepo: Worktree),
                Prompt: prompt,
                Model: model, Effort: null, Tools: null,
                IsReview: false, IsReviewFlow: reviewFlow, Review: null,
                Cols: 80, Rows: 24,
                ServerUrl: "http://kcap.invalid",
                DaemonBridgeUrl: null,
                CapacitorPath: _stubPath,
                DaemonId: "agy-engine-live",
                DaemonEpoch: _config.DaemonEpoch!,
                FlowResultCapabilityUrl: reviewFlow ? "http://127.0.0.1:1/0123456789abcdef0123456789abcdef" : null,
                RequiresBrokeredResultDelivery: reviewFlow);

            var launched = Stopwatch.StartNew();
            _start = await factory.StartAsync(_ctx, CancellationToken.None).WaitAsync(LaunchBudget);
            Log($"launch ready in {launched.Elapsed.TotalSeconds:F1}s cascade={_start.Value.Transcript!.AcpSessionId} model={_start.Value.Transcript!.ResolvedModel}");

            var transcript = _start.Value.Transcript!;
            _reader = Task.Run(async () => {
                await foreach (var env in transcript.Envelopes.ReadAllAsync())
                    lock (_envelopes) _envelopes.Add(env);
            });
        }

        public IReadOnlyList<AcpMcpServerSpec> InjectedForReview() =>
            AntigravityHostedAgentRuntimeFactory.BuildReviewFlowMcp(_ctx!);

        public List<AcpEventEnvelope> Envelopes() {
            lock (_envelopes) return [.. _envelopes];
        }

        /// <summary>The turn's user message is written once the worker holds the gate, so waiting for it first keeps
        /// <c>WaitForTurnIdleAsync</c> from returning against a gate the worker has not taken yet.</summary>
        public async Task AwaitTurnAsync(int turns, TimeSpan? budget = null) {
            var deadline = Stopwatch.StartNew();

            while (Envelopes().Count(e => e.Kind == AcpEventKind.UserMessage) < turns) {
                if (deadline.Elapsed > TurnBudget) throw new TimeoutException($"turn {turns} never started");
                await Task.Delay(50);
            }

            using var cts = new CancellationTokenSource(budget ?? TurnBudget);
            await Runtime.WaitForTurnIdleAsync(cts.Token);
        }

        public List<string> StubCalls() => File.Exists(_stubLog) ? [.. File.ReadAllLines(_stubLog)] : [];

        public List<Proc> EngineTree() {
            if (_enginePid is not { } root) return [];

            var all   = Ps();
            var tree  = new List<Proc>();
            var queue = new Queue<int>([root]);

            while (queue.TryDequeue(out var pid)) {
                foreach (var p in all.Where(p => p.Pid == pid)) tree.Add(p);
                foreach (var child in all.Where(p => p.Ppid == pid)) queue.Enqueue(child.Pid);
            }

            return tree;
        }

        public async Task<Proc> WaitForDescendantAsync(Func<string, bool> match, TimeSpan budget) {
            var clock = Stopwatch.StartNew();

            while (clock.Elapsed < budget) {
                if (EngineTree().FirstOrDefault(p => p.Pid != _enginePid && match(p.Cmd)) is { Pid: > 0 } found) return found;
                await Task.Delay(250);
            }

            throw new TimeoutException("the agent never started the command");
        }

        public async Task TerminateAndAssertNothingSurvivesAsync(IReadOnlyList<int>? watched = null) {
            var tree = watched ?? EngineTree().Select(p => p.Pid).ToList();
            var home = _home!;

            var clock = Stopwatch.StartNew();
            await Runtime.TerminateAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await Runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            Log($"terminate+dispose took {clock.Elapsed.TotalSeconds:F1}s");

            var alive = tree.Where(IsAlive).ToList();
            Log($"after terminate: watched=[{string.Join(",", tree)}] alive=[{string.Join(",", alive)}]");
            await Assert.That(alive).IsEmpty().Because("terminate must kill the engine's whole tree");

            await AssertNoEngineSurvivesAsync();

            await Assert.That(Directory.Exists(home)).IsFalse().Because("disposal removes the launch home once the engine exited");
        }

        public async Task AssertNoEngineSurvivesAsync() {
            var leftovers = Ps().Where(p => p.Cmd.Contains("language_server") && _home is not null && p.Cmd.Contains(_home)).ToList();
            Log($"language_server processes naming this home: {leftovers.Count}");
            await Assert.That(leftovers).IsEmpty();
        }

        static bool IsAlive(int pid) => Ps().Any(p => p.Pid == pid);

        static List<Proc> Ps() {
            var psi = new ProcessStartInfo("/bin/ps") { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var arg in (string[])["-axww", "-o", "pid=,ppid=,command="]) psi.ArgumentList.Add(arg);

            using var ps  = Process.Start(psi)!;
            var       out_ = ps.StandardOutput.ReadToEnd();
            ps.WaitForExit();

            return out_.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries))
                .Where(parts => parts.Length == 3)
                .Select(parts => new Proc(int.Parse(parts[0]), int.Parse(parts[1]), parts[2]))
                .ToList();
        }

        public void Log(string message) {
            var line = $"[engine-live:{_label}] {message}";
            Console.WriteLine(line);
            if (_logPath is { Length: > 0 }) File.AppendAllText(_logPath, line + Environment.NewLine);
        }

        public void LogEnvelopes(IReadOnlyList<AcpEventEnvelope> envelopes) {
            Log($"envelope kinds: {string.Join(", ", envelopes.GroupBy(e => e.Kind).Select(g => $"{g.Key}×{g.Count()}"))}");

            foreach (var e in envelopes) {
                var text = e.Kind switch {
                    AcpEventKind.ToolCall   => $"id={e.ToolCallId} name={e.ToolName} input={e.ToolInputJson}",
                    AcpEventKind.ToolResult => $"id={e.ToolCallId} error={e.ToolIsError} result={Quote(e.ToolResult)}",
                    AcpEventKind.Usage      => $"model={e.Model} context={e.ContextUsedTokens}",
                    AcpEventKind.TokenUsage => $"model={e.Model} input={e.UsageInputTokens} cached={e.UsageCachedInputTokens} output={e.UsageOutputTokens}",
                    _                       => Quote(e.Text)
                };
                Log($"  {e.Kind}: {text}");
            }
        }

        public void LogPermissions() {
            foreach (var p in Client.Prompts) Log($"permission step={p.Step} action={p.Action} target={p.Target}");
            foreach (var a in Client.Answers) Log($"answered step={a.Step} allow={a.Allow}");
        }

        public void LogStatuses() =>
            Log($"run statuses: {string.Join(" → ", Client.Statuses.Select(s => $"{s.Status.Replace("CASCADE_RUN_STATUS_", "")}@{s.At.TotalSeconds:F1}s"))}");

        static string Quote(string? s) => s is null ? "null" : $"\"{(s.Length > 300 ? s[..300] + "…" : s).Replace("\n", "\\n")}\"";

        public async ValueTask DisposeAsync() {
            if (_start is { } start) {
                try { await start.Runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)); } catch { /* leak backstop */ }
            }

            if (_reader is { } reader) await reader.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { }, TaskScheduler.Default);

            _tmp.Dispose();
            _daemons.Dispose();
        }
    }

    /// <summary>Stands in for <c>kcap mcp flow-result</c>: serves the reserved channel's tool names and records each call.</summary>
    const string StubScript = """
        #!/usr/bin/env python3
        import json, sys
        LOG = "__LOG__"
        def log(m):
            with open(LOG, "a") as f:
                f.write(m + "\n")
        TOOLS = [
            {"name": "submit_review_result", "description": "Submit the review result.",
             "inputSchema": {"type": "object", "properties": {"verdict": {"type": "string"}, "summary": {"type": "string"}},
                             "required": ["verdict", "summary"]}},
            {"name": "send_flow_message", "description": "Send a message to the flow driver.",
             "inputSchema": {"type": "object", "properties": {"text": {"type": "string"}}, "required": ["text"]}},
        ]
        def reply(mid, result=None, error=None):
            msg = {"jsonrpc": "2.0", "id": mid}
            if error is None: msg["result"] = result
            else: msg["error"] = error
            sys.stdout.write(json.dumps(msg) + "\n")
            sys.stdout.flush()
        log("started " + " ".join(sys.argv[1:]))
        while True:
            line = sys.stdin.readline()
            if not line: break
            line = line.strip()
            if not line: continue
            try: msg = json.loads(line)
            except Exception: continue
            mid, method = msg.get("id"), msg.get("method")
            if mid is None: continue
            if method == "initialize":
                reply(mid, {"protocolVersion": msg.get("params", {}).get("protocolVersion", "2024-11-05"),
                            "capabilities": {"tools": {}}, "serverInfo": {"name": "kcap-flow-result", "version": "0.0.1"}})
            elif method == "tools/list":
                reply(mid, {"tools": TOOLS})
            elif method == "tools/call":
                params = msg.get("params", {})
                log("call " + json.dumps(params))
                reply(mid, {"content": [{"type": "text", "text": "STUB-ACCEPTED " + params.get("name", "")}]})
            elif method == "ping":
                reply(mid, {})
            else:
                reply(mid, error={"code": -32601, "message": "method not found"})
        """;
}
