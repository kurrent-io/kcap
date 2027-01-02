using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness.Kiro;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Cli.Harness.Claude;
using Capacitor.Cli.Recording.PrDetection;
using Capacitor.Telemetry.Catalog;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>What <c>kcap mcp --toolsets</c> serves, and what sharing a process changes for a toolset.</summary>
public class McpToolsetServerTests {
    const string Url = "https://kcap.test";

    /// <summary>What Claude Code keeps of a server's instructions; older versions kept the first 2,048.</summary>
    const int InstructionsCap = 4096, OldInstructionsCap = 2048;

    [TempConfigRoot] public required TempConfigRoot Config { get; init; }
    [TempDir]        public required TempDir        Work   { get; init; }

    readonly ConcurrentQueue<string> _paths = [];
    int _scopeAsked;

    McpToolsetServer Server(
            FakePassesApi? passes = null, bool outOfScope = false, bool nextWorkNudgeDisabled = false, TimeProvider? clock = null,
            Func<Task<bool>>? scopeCheck = null) {
        var profiles = Resolutions.Of(new Profile { ServerUrl = Url, DisableNextWorkNudge = nextWorkNudgeDisabled });
        var tokens   = AuthFixtures.NewTokenStore(Config.Root);
        var router   = new GitProviderRouter();
        var workdir  = new WorkingDirectory(Work.Path);
        var time     = TimeProvider.System;
        var startup  = NoTelemetry.Startup;
        var scope    = new McpCaptureScope(Config.Root, profiles, router, new UserHome(Work.Path), workdir, time);
        var http     = new RecordingCapacitorHttpClient(new AuthHttpScript(request => {
            _paths.Enqueue(request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }));

        return new(
            new(Config.Root, profiles, tokens, http, startup, router, workdir, scope, HostedAgent.Terminal, time),
            new(Config.Root, profiles, tokens, http, startup, workdir, scope, time),
            new(Config.Root, profiles, tokens, http, startup, router, workdir, time),
            new(Config.Root, profiles, tokens, http, startup, router, workdir, time),
            new(Config.Root, profiles, tokens, http, startup, time),
            new(Config.Root, profiles, tokens, http, startup, router, workdir, time),
            new(Config.Root, profiles, tokens, http, startup, router, workdir, time),
            new(Config.Root, profiles, tokens, http, startup, router, workdir, time),
            new(Config.Root, profiles, tokens, http, startup, scope, time),
            new(Config.Root, profiles, tokens, http, startup, time),
            new(passes ?? new FakePassesApi(), Url, clock ?? time, () => null),
            new(Config.Root, profiles, tokens, http, startup, router, workdir, time),
            new(Config.Root, profiles, tokens, http, startup, clock ?? time),
            () => {
                _scopeAsked++;
                return scopeCheck?.Invoke() ?? Task.FromResult(outOfScope);
            });
    }

    static McpToolsetOptions Options(params string[] toolsets) => new(toolsets.ToHashSet(), ReadOnly: false, Pr: null, Driver: null);

    /// <summary>The combinations whose instructions have to fit; others may not.</summary>
    static readonly Dictionary<string, string[]> Combinations = new() {
        ["kcap-work"]      = ["workitems", "plans", "sessions", "review", "handoff", "analytics"],
        ["kcap-knowledge"] = ["memory", "knowledge"],
        ["kcap-sharing"]   = ["pages", "sharing", "pass"],
        ["kcap-flows"]     = ["flows"],
    };

    /// <param name="name">One of <see cref="Combinations"/>.</param>
    static Task<IReadOnlyList<McpToolset>> ToolsetsAsync(McpToolsetServer server, string name) =>
        server.ToolsetsAsync(Options(Combinations[name]));

    static string Request(int id, string method) => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method }.ToJsonString();

    static string Call(int id, string tool, JsonObject? arguments = null) => new JsonObject {
        ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call",
        ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments ?? new JsonObject() },
    }.ToJsonString();

    static Task ServeAsync(TextReader input, McpLoopOutput output, IReadOnlyList<McpToolset> toolsets, bool readOnly = false) =>
        McpServerHost.ServeAsync(input, output, "kcap-test", "test", toolsets, readOnly, TimeProvider.System);

    static async Task<McpLoopOutput> AnswersAsync(IReadOnlyList<McpToolset> toolsets, bool readOnly, params string[] requests) {
        var output = new McpLoopOutput();
        await ServeAsync(new StringReader(string.Join('\n', requests)), output, toolsets, readOnly).WithinDeadlineAsync("the server to answer and stop");
        return output;
    }

    static List<string> Listed(JsonObject response) =>
        [.. response["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>())];

    static string Text(JsonObject response) => response["result"]!["content"]![0]!["text"]!.GetValue<string>();

    static bool IsError(JsonObject response) => response["result"]!["isError"]?.GetValue<bool>() is true;

    static string Joined(IEnumerable<McpToolset> toolsets) => string.Join(",", toolsets.Select(t => t.Name));

    [Test]
    [Arguments("kcap-work", 46, 27)]
    [Arguments("kcap-knowledge", 18, 7)]
    [Arguments("kcap-sharing", 19, 11)]
    [Arguments("kcap-flows", 16, 5)]
    public async Task A_server_lists_every_tool_of_its_toolsets_once(string server, int count, int reads) {
        foreach (var readOnly in (bool[])[false, true]) {
            await using var output = await AnswersAsync(await ToolsetsAsync(Server(), server), readOnly, Request(1, "tools/list"));

            var listed = Listed(output.To(1));

            await Assert.That(listed.Count).IsEqualTo(readOnly ? reads : count);
            await Assert.That(listed.Distinct().Count()).IsEqualTo(listed.Count);
        }
    }

    /// <summary>A reviewer's calls are approved by this table with nobody watching, so it may hold nothing the server it is
    /// launched with does not list, and a tool it lacks ends the round.</summary>
    [Test]
    public async Task A_reviewers_approved_tools_are_exactly_what_its_server_lists() {
        var launch = McpToolsetOptions.Parse([.. KcapMcpRegistry.Resolve("kcap-work")!.Args.Skip(1)], out _)!;
        await using var output = await AnswersAsync(await Server().ToolsetsAsync(launch), launch.ReadOnly, Request(1, "tools/list"));

        await Assert.That(Listed(output.To(1))).IsEquivalentTo(KcapMcpRegistry.ReviewFlowUnattendedSafeTools["kcap-work"]);
    }

    [Test]
    public async Task A_read_only_servers_instructions_name_no_tool_it_refuses() {
        await using var output = await AnswersAsync(await ToolsetsAsync(Server(), "kcap-work"), readOnly: true, Request(1, "initialize"));

        var instructions = output.To(1)["result"]!["instructions"]!.GetValue<string>();
        var refused = Combinations["kcap-work"].SelectMany(t => McpToolsetTools.ByToolset[t])
            .Where(t => t.Annotations.ReadOnlyHint is not true).Select(t => t.Name).Where(name => instructions.Contains(name, StringComparison.Ordinal));

        await Assert.That(refused).IsEmpty();
        await Assert.That(instructions).Contains("list_repo_plans");
    }

    [Test]
    public async Task All_toolsets_fit_in_one_process() {
        var toolsets = await Server().ToolsetsAsync(Options([.. KcapMcpToolsets.Names]));

        await using var output = await AnswersAsync(toolsets, readOnly: false, Request(1, "tools/list"));

        await Assert.That(Joined(toolsets)).IsEqualTo(string.Join(",", KcapMcpToolsets.Names));
        await Assert.That(Listed(output.To(1)).Count).IsEqualTo(toolsets.Sum(t => t.Tools.Count));
    }

    [Test]
    public async Task A_read_only_server_refuses_a_write_it_does_not_list() {
        await using var output = await AnswersAsync(
            await ToolsetsAsync(Server(), "kcap-work"), readOnly: true, Call(1, "start_work", new() { ["work_item_id"] = "wi-1" }));

        await Assert.That(IsError(output.To(1))).IsTrue();
        await Assert.That(Text(output.To(1))).IsEqualTo("`start_work` is not available: this server is read-only.");
        await Assert.That(_paths).IsEmpty();
    }

    /// <summary>An agent whose notes or rules still say the old name is told the new one, and the call does not run.</summary>
    [Test]
    [MethodDataSource(nameof(RenamedTools))]
    public async Task A_call_to_a_renamed_tool_is_told_the_new_name(string old, string current) {
        var toolset = McpToolsetTools.ByToolset.Single(t => t.Value.Any(tool => tool.Name == current)).Key;

        foreach (var (served, readOnly) in ((string[], bool)[])[([.. KcapMcpToolsets.Names], false), ([toolset], false), ([toolset], true)]) {
            await using var output = await AnswersAsync(await Server().ToolsetsAsync(Options(served)), readOnly, Call(1, old), Request(2, "tools/list"));

            await Assert.That(Text(output.To(1))).IsEqualTo($"`{old}` is now `{current}`.");
            await Assert.That(IsError(output.To(1))).IsTrue();
            await Assert.That(Listed(output.To(2))).DoesNotContain(old);
        }
        await Assert.That(_paths).IsEmpty();
    }

    public static IEnumerable<Func<(string, string)>> RenamedTools() =>
        KcapMcpReplacements.RenamedTools.Select(r => (Func<(string, string)>)(() => (r.Key, r.Value)));

    [Test]
    public async Task A_renamed_tool_of_a_toolset_the_server_has_not_is_unknown() {
        await using var output = await AnswersAsync(await ToolsetsAsync(Server(), "kcap-knowledge"), readOnly: false, Call(1, "what_else"));

        await Assert.That(Text(output.To(1))).IsEqualTo("Error: Unknown tool: what_else");
    }

    [Test]
    public async Task A_bound_pr_answers_a_call_that_names_none() {
        await using var output = await AnswersAsync(
            await Server().ToolsetsAsync(Options("review") with { Pr = new("acme", "widget", 7) }), readOnly: false, Call(1, "get_pr_summary"));

        await Assert.That(_paths).Contains(p => p.Contains("acme/widget/pulls/7", StringComparison.Ordinal));
    }

    [Test]
    public async Task Toolsets_come_in_kcaps_order_whatever_the_caller_wrote() =>
        await Assert.That(Joined(await Server().ToolsetsAsync(Options("flows", "analytics", "pages", "plans")))).IsEqualTo("plans,analytics,pages,flows");

    [Test]
    public async Task Pages_alone_bring_only_their_tools_and_instructions_and_no_pass_check() {
        var passes = new FakePassesApi();
        await using var output = await AnswersAsync(
            await Server(passes).ToolsetsAsync(Options("pages")), readOnly: false, Request(1, "initialize"), Request(2, "tools/list"));

        await Assert.That(Listed(output.To(2))).IsEquivalentTo(McpArtefactsServer.BuildToolsList().Select(t => t.Name));
        await Assert.That(output.To(1)["result"]!["instructions"]!.GetValue<string>()).IsEqualTo(McpArtefactsServer.ServerInstructions);
        await Assert.That(passes.OfferedAsked).IsEqualTo(0);
    }

    /// <summary>The telemetry catalog holds one name for each toolset, and a name it does not hold is counted as <c>other</c>.</summary>
    [Test]
    public async Task Calls_are_counted_under_the_server_each_toolset_has_alone() {
        var counted = McpServerHost.ToolsByTelemetryServer(await Server().ToolsetsAsync(Options([.. KcapMcpToolsets.Names])));

        await Assert.That(counted.Count).IsEqualTo(KcapMcpToolsets.Names.Count);
        foreach (var (server, tools) in counted)
            await Assert.That(tools.Except(McpServerTools.ByServer[server])).IsEmpty().Because(server);
    }

    void PendingInKiro(Guid session, string server, string tool) {
        Work.CreateDir($"sessions/workspace/{KiroKasSessions.DirName(session)}");
        Work.CreateFile($"sessions/workspace/{KiroKasSessions.DirName(session)}/{KiroKasSessions.MessagesFile}", new JsonObject {
            ["payload"] = new JsonObject {
                ["type"] = "tool_call", ["toolCallId"] = "t1", ["title"] = $"@{server}/{tool}", ["args"] = new JsonObject(),
            },
        }.ToJsonString());
    }

    /// <summary>The toolsets with each call answered by the Kiro session it is found to come from.</summary>
    /// <param name="together">How many calls have to be running before any of them looks.</param>
    async Task<IReadOnlyList<McpToolset>> AnsweringTheCallerAsync(int together, params string[] toolsets) {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        return [.. (await Server().ToolsetsAsync(Options(toolsets))).Select(t => t with {
            OrderKey = null,
            Call = async (id, request) => {
                if (Interlocked.Decrement(ref together) == 0) arrived.SetResult();
                await arrived.Task;
                var caller = HarnessRequesterContext.KasCaller(name => name switch {
                    "KIRO_HOME"              => Work.Path,
                    "KIRO_CUSTOM_USER_AGENT" => "kiro",
                    _                        => null,
                });
                return McpResponses.ToolResult(id, caller ?? "none");
            },
        })];
    }

    /// <summary>One process can answer calls from two sessions at once.</summary>
    [Test]
    public async Task Calls_of_two_sessions_at_once_are_each_found() {
        var (planner, reader) = (Guid.NewGuid(), Guid.NewGuid());
        PendingInKiro(planner, "kcap-work", "get_plan");
        PendingInKiro(reader, "kcap-sharing", "list_my_pages");

        await using var output = await AnswersAsync(
            await AnsweringTheCallerAsync(together: 2, "plans", "pages"), readOnly: false, Call(1, "get_plan"), Call(2, "list_my_pages"));

        await Assert.That(Text(output.To(1))).IsEqualTo(planner.ToString("N"));
        await Assert.That(Text(output.To(2))).IsEqualTo(reader.ToString("N"));
    }

    [Test]
    [Arguments("kcap-work")]
    [Arguments("kcap-plans")]
    [Arguments("kcap")]
    public async Task A_tool_no_toolset_has_is_not_looked_up(string server) {
        PendingInKiro(Guid.NewGuid(), server, "no_such_tool");

        await using var output = await AnswersAsync(await AnsweringTheCallerAsync(together: 1, "plans"), readOnly: false, Call(1, "no_such_tool"));

        await Assert.That(Text(output.To(1))).IsEqualTo("none");
    }

    /// <summary>The check can run git and reads the hook's verdict, so a server asks once for all its toolsets and not at
    /// all when none uses the answer.</summary>
    [Test]
    [Arguments(1, "workitems", "plans", "pages")]
    [Arguments(1, "pages", "sharing")]
    [Arguments(0, "sessions", "review", "handoff", "analytics", "memory", "knowledge", "sharing", "pass", "flows")]
    public async Task Capture_scope_is_asked_at_most_once(int asked, params string[] toolsets) {
        await Server().ToolsetsAsync(Options(toolsets));

        await Assert.That(_scopeAsked).IsEqualTo(asked);
    }

    [Test]
    public async Task Every_toolset_that_depends_on_the_scope_gets_the_answer() {
        var texts = (await Server(outOfScope: true).ToolsetsAsync(Options("workitems", "plans", "pages"))).ToDictionary(t => t.Name, t => t.Instructions);

        await Assert.That(texts["workitems"]).IsEqualTo(McpWorkItemsServer.OutOfScopeInstructions);
        await Assert.That(texts["plans"]).IsEqualTo(McpPlansServer.OutOfScopeInstructions);
        await Assert.That(texts["pages"]).IsEqualTo(McpArtefactsServer.OutOfScopeInstructions);
    }

    static async Task AssertToldTheSessionIsOutOfScope(Task<IReadOnlyList<McpToolset>> starting) {
        var toolsets = await starting.WithinDeadlineAsync("the server to start without the scope");
        var texts    = toolsets.ToDictionary(t => t.Name, t => t.Instructions);

        await Assert.That(texts["workitems"]).IsEqualTo(McpWorkItemsServer.OutOfScopeInstructions);
        await Assert.That(texts["plans"]).IsEqualTo(McpPlansServer.OutOfScopeInstructions);
        await Assert.That(texts["sessions"]).IsEqualTo(McpSessionsServer.ServerInstructions);
    }

    /// <summary>An undecided session may be one the user keeps out of kcap, so its agent must not be told to declare
    /// anything; the toolsets that do not depend on the scope still start.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_scope_check_that_hangs_reads_as_out_of_scope_after_six_seconds(bool blocksItsThread) {
        var time   = new ArmedTimeProvider();
        var budget = TimeSpan.FromSeconds(6);
        using var release = new ManualResetEventSlim();
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        try {
            var server   = Server(clock: time, scopeCheck: () => {
                if (blocksItsThread) release.Wait(BoundedWait.Deadline);
                return pending.Task;
            });
            var starting = Task.Run(() => ToolsetsAsync(server, "kcap-work"));

            await BoundedWait.UntilAsync(() => time.ArmedSince(0, budget), "the start to wait on the scope check");
            time.Advance(budget);

            await AssertToldTheSessionIsOutOfScope(starting);
        } finally {
            release.Set();
            pending.TrySetResult(false);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_scope_check_that_fails_reads_as_out_of_scope(bool throwsAtOnce) =>
        await AssertToldTheSessionIsOutOfScope(ToolsetsAsync(
            Server(scopeCheck: () => throwsAtOnce ? throw new InvalidOperationException("boom") : Task.FromException<bool>(new InvalidOperationException("boom"))),
            "kcap-work"));

    static readonly string[] PassTools = [.. McpPassServer.BuildToolsList().Select(t => t.Name)];

    [Test]
    public async Task A_server_without_passes_leaves_out_only_the_pass_tools() {
        await using var output = await AnswersAsync(
            await ToolsetsAsync(Server(new FakePassesApi { Offered = false }), "kcap-sharing"), readOnly: false, Request(1, "tools/list"));

        await Assert.That(Listed(output.To(1)).Count).IsEqualTo(12);
        await Assert.That(Listed(output.To(1)).Intersect(PassTools)).IsEmpty();
    }

    /// <summary>Clients list tools once, so a slow answer that hid them would hide them for the whole session. Only the wait
    /// ends: the request may be refreshing a token other calls share.</summary>
    [Test]
    public async Task A_slow_offer_check_holds_up_only_the_list_and_that_for_three_seconds() {
        var time    = new ArmedTimeProvider();
        var budget  = TimeSpan.FromSeconds(3);
        var offered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var passes  = new FakePassesApi { OnOffered = () => offered.Task };
        var input   = new McpLoopInput();
        await using var output = new McpLoopOutput();

        var serving = ServeAsync(input, output, await ToolsetsAsync(Server(passes, clock: time), "kcap-sharing"));
        input.Add(Request(1, "tools/list"));
        input.Add(Request(2, "initialize"));
        input.Add(Call(3, "list_my_pages"));
        input.Add(Call(4, "list_sharing_grants", new() { ["object_key"] = "k" }));
        await output.WaitForAsync(3);

        await Assert.That(output.Ids).IsEquivalentTo(["2", "3", "4"]);

        await BoundedWait.UntilAsync(() => time.ArmedSince(0, budget), "the list to wait on the offer check");
        time.Advance(budget);
        await output.WaitForAsync(4);

        await Assert.That(Listed(output.To(1)).Count).IsEqualTo(19);
        await Assert.That(passes.OfferedToken.IsCancellationRequested).IsFalse();

        input.Add(Call(5, "catch_me_up"));
        offered.SetResult(false);
        input.End();
        await serving.WithinDeadlineAsync("the server to stop");

        await Assert.That(IsError(output.To(5))).IsTrue();
        await Assert.That(Text(output.To(5))).IsEqualTo(McpPassServer.NotOffered);
        await Assert.That(passes.CatchUpAsked).IsEmpty();
        await Assert.That(passes.OfferedAsked).IsEqualTo(1);
    }

    /// <summary>With no answer to go by, the server the call reaches decides.</summary>
    [Test]
    public async Task A_pass_call_goes_ahead_after_ten_seconds_without_an_answer() {
        var time    = new ArmedTimeProvider();
        var budget  = TimeSpan.FromSeconds(10);
        var offered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var passes  = new FakePassesApi { OnOffered = () => offered.Task };
        var input   = new McpLoopInput();
        await using var output = new McpLoopOutput();

        var serving = ServeAsync(input, output, await ToolsetsAsync(Server(passes, clock: time), "kcap-sharing"));
        input.Add(Request(1, "tools/list"));
        await BoundedWait.UntilAsync(() => time.ArmedSince(0, TimeSpan.FromSeconds(3)), "the list to wait on the offer check");
        time.Advance(TimeSpan.FromSeconds(3));
        await output.WaitForAsync(1);

        input.Add(Call(2, "catch_me_up"));
        input.End();
        await BoundedWait.UntilAsync(() => time.ArmedSince(0, budget), "the call to wait on the offer check");
        await Assert.That(passes.CatchUpAsked).IsEmpty();

        time.Advance(budget);
        await serving.WithinDeadlineAsync("the server to stop");

        await Assert.That(IsError(output.To(2))).IsFalse();
        await Assert.That(passes.CatchUpAsked.Count).IsEqualTo(1);
    }

    /// <summary>A server that was down when the session started is asked again by the first call.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_failed_offer_check_lists_the_pass_tools_and_a_call_asks_again(bool offeredAfterAll) {
        var asked  = 0;
        var passes = new FakePassesApi {
            OnOffered = () => asked++ == 0 ? Task.FromException<bool>(new HttpRequestException("down")) : Task.FromResult(offeredAfterAll),
        };
        var input = new McpLoopInput();
        await using var output = new McpLoopOutput();

        var serving = ServeAsync(input, output, await ToolsetsAsync(Server(passes), "kcap-sharing"));
        input.Add(Request(1, "tools/list"));
        await output.WaitForAsync(1);
        input.Add(Call(2, "catch_me_up"));
        input.End();
        await serving.WithinDeadlineAsync("the server to stop");

        await Assert.That(Listed(output.To(1)).Count).IsEqualTo(19);
        await Assert.That(IsError(output.To(2))).IsEqualTo(!offeredAfterAll);
        await Assert.That(passes.CatchUpAsked.Count).IsEqualTo(offeredAfterAll ? 1 : 0);
    }

    [Test]
    public async Task A_server_address_without_a_scheme_is_named_where_passes_share_a_process() {
        var passes = new FakePassesApi();
        var server = new McpPassServer(passes, "kcap.test", TimeProvider.System, () => null);

        await using var shared = await AnswersAsync([server.SharedToolset()], readOnly: false, Call(1, "catch_me_up"));
        await Assert.That(Text(shared.To(1))).IsEqualTo(HttpClientExtensions.SchemeMissingHint);
        await Assert.That(passes.CatchUpAsked).IsEmpty();

        await using var alone = await AnswersAsync([server.Toolset()], readOnly: false, Call(1, "catch_me_up"));
        await Assert.That(passes.CatchUpAsked.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Passes_alone_are_still_left_out_when_the_check_fails() {
        var passes = new FakePassesApi { OnOffered = () => Task.FromException<bool>(new HttpRequestException("down")) };

        await using var output = await AnswersAsync(await Server(passes).ToolsetsAsync(Options("pass")), readOnly: false, Request(1, "tools/list"));

        await Assert.That(Listed(output.To(1))).IsEmpty();
    }

    static string Instructions(IEnumerable<McpToolset> toolsets) => string.Join(' ', toolsets.Select(t => t.Instructions).OfType<string>());

    [Test]
    [NotInParallel]
    [Arguments("cli")]
    [Arguments("sdk-cli")]
    public async Task A_servers_instructions_fit_in_what_Claude_Code_keeps(string entrypoint) {
        using var env = EnvScope.Exclusive(ClaudeEntrypoint.Var, entrypoint);

        foreach (var server in Combinations.Keys)
        foreach (var outOfScope in (bool[])[false, true])
        foreach (var nextWorkNudgeDisabled in (bool[])[false, true]) {
            var toolsets = await ToolsetsAsync(Server(outOfScope: outOfScope, nextWorkNudgeDisabled: nextWorkNudgeDisabled), server);

            await Assert.That(Instructions(toolsets).Length).IsLessThanOrEqualTo(InstructionsCap)
                .Because($"{server}, out of scope: {outOfScope}, next-work reminders off: {nextWorkNudgeDisabled}");
        }
    }

    [Test]
    public async Task The_longest_flows_instructions_fit_in_what_Claude_Code_keeps() {
        var hosted = SessionStartAudience.From(HostedAgent.Terminal with { AgentId = "agent-1" });

        await Assert.That(McpFlowsServer.InstructionsFor(hosted, takesWakeUps: true)!.Length).IsLessThanOrEqualTo(InstructionsCap);
    }

    [Test]
    [NotInParallel]
    public async Task The_work_instructions_keep_the_completion_rule_where_older_Claude_Code_versions_cut_them() {
        using var env = EnvScope.Exclusive(ClaudeEntrypoint.Var, "cli");

        var instructions = Instructions(await ToolsetsAsync(Server(), "kcap-work"));

        await Assert.That(instructions[..OldInstructionsCap]).Contains(NextWorkEmitter.CompletionInstruction);
    }
}
