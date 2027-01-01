using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core.Telemetry;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>One server process over two toolsets: <c>a</c>, whose calls run in arrival order, and <c>b</c>.</summary>
public class McpServerHostTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    static McpTool Tool(string name, bool reads) =>
        new(name, "Does it.", new("object", [], []), reads ? McpToolAnnotations.Read : McpToolAnnotations.Additive);

    static Task<string> Done(JsonNode id, JsonObject request) => Task.FromResult(McpResponses.ToolResult(id, "done"));

    static McpToolset A(Func<JsonNode, JsonObject, Task<string>>? call = null) =>
        new("a", [Tool("a_one", reads: true)], call ?? Done) { Instructions = "About a.", OrderKey = McpStdioLoop.InArrivalOrder };

    static McpToolset B(Func<JsonNode, JsonObject, Task<string>>? call = null) =>
        new("b", [Tool("b_one", reads: false)], call ?? Done) { Instructions = "About b." };

    static string Request(int id, string method) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method }.ToJsonString();

    static string Call(int id, string tool) => new JsonObject {
        ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = tool },
    }.ToJsonString();

    static Task ServeAsync(TextReader input, McpLoopOutput output, IReadOnlyList<McpToolset> toolsets, bool readOnly = false,
            Action<string, bool, TimeSpan>? toolCalled = null) =>
        McpServerHost.ServeAsync(input, output, "kcap-test", "test", toolsets, readOnly, TimeProvider.System, toolCalled);

    static async Task<McpLoopOutput> AnswersAsync(IReadOnlyList<McpToolset> toolsets, bool readOnly, params string[] requests) {
        var output = new McpLoopOutput();
        await ServeAsync(new StringReader(string.Join('\n', requests)), output, toolsets, readOnly);
        return output;
    }

    static IEnumerable<string> Listed(JsonObject response) =>
        response["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>());

    static string Text(JsonObject response) => response["result"]!["content"]![0]!["text"]!.GetValue<string>();

    static bool IsError(JsonObject response) => response["result"]!["isError"]?.GetValue<bool>() is true;

    [Test]
    public async Task Tools_are_listed_in_toolset_order() {
        await using var output = await AnswersAsync([A(), B()], readOnly: false, Request(1, "tools/list"));

        await Assert.That(string.Join(",", Listed(output.To(1)))).IsEqualTo("a_one,b_one");
    }

    [Test]
    public async Task Initialize_joins_the_instructions_and_skips_a_toolset_without_any() {
        var silent = new McpToolset("c", [], Done);
        await using var output = await AnswersAsync([A(), silent, B()], readOnly: false, Request(1, "initialize"));

        await Assert.That(output.To(1)["result"]!["serverInfo"]!["name"]!.GetValue<string>()).IsEqualTo("kcap-test");
        await Assert.That(output.To(1)["result"]!["instructions"]!.GetValue<string>()).IsEqualTo("About a. About b.");
    }

    [Test]
    public async Task Initialize_carries_no_instructions_when_no_toolset_has_any() {
        await using var output = await AnswersAsync([new McpToolset("c", [], Done)], readOnly: false, Request(1, "initialize"));

        await Assert.That(output.To(1)["result"]!.AsObject().ContainsKey("instructions")).IsFalse();
    }

    [Test]
    public async Task A_held_ordered_call_holds_up_only_the_calls_ordered_with_it() {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new ConcurrentQueue<string>();
        await using var output = new McpLoopOutput();
        var a = A(async (id, _) => {
            started.Enqueue(id.ToJsonString());
            if (id.GetValue<int>() == 1) await release.Task;
            return McpResponses.ToolResult(id, "done");
        });

        var serving = ServeAsync(
            new StringReader(string.Join('\n', Call(1, "a_one"), Call(2, "a_one"), Call(3, "b_one"), Request(4, "ping"), Request(5, "initialize"))),
            output, [a, B()]);
        await output.WaitForAsync(3);

        await Assert.That(output.Ids).IsEquivalentTo(["3", "4", "5"]);
        await Assert.That(started).DoesNotContain("2");

        release.SetResult();
        await serving;

        await Assert.That(string.Join(",", started)).IsEqualTo("1,2");
        await Assert.That(string.Join(",", output.Ids.Skip(3))).IsEqualTo("1,2");
    }

    /// <summary>Two toolsets that both run their calls in arrival order do not wait for each other.</summary>
    [Test]
    public async Task The_same_order_key_in_two_toolsets_is_two_orders() {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var output = new McpLoopOutput();

        var serving = ServeAsync(new StringReader(string.Join('\n', Call(1, "a_one"), Call(2, "b_one"))), output,
            [A((_, _) => release.Task), B() with { OrderKey = McpStdioLoop.InArrivalOrder }]);
        await output.WaitForAsync(1);

        await Assert.That(output.Ids.Single()).IsEqualTo("2");

        release.SetResult(McpResponses.ToolResult(1, "done"));
        await serving;
    }

    [Test]
    public async Task A_toolset_that_is_not_offered_is_neither_listed_nor_callable() {
        var ran = false;
        var b = B((id, request) => {
            ran = true;
            return Done(id, request);
        }) with { IsOffered = () => Task.FromResult(false) };

        await using var output = await AnswersAsync([A(), b], readOnly: false, Request(1, "tools/list"), Call(2, "b_one"));

        await Assert.That(string.Join(",", Listed(output.To(1)))).IsEqualTo("a_one");
        await Assert.That(IsError(output.To(2))).IsTrue();
        await Assert.That(ran).IsFalse();
    }

    [Test]
    public async Task A_pending_offer_holds_up_only_the_tool_list_and_that_toolsets_calls() {
        var offered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked   = 0;
        var b       = B() with { IsOffered = () => { Interlocked.Increment(ref asked); return offered.Task; } };
        await using var output = new McpLoopOutput();

        var serving = ServeAsync(
            new StringReader(string.Join('\n', Request(1, "tools/list"), Call(2, "b_one"), Request(3, "initialize"), Call(4, "a_one"))),
            output, [A(), b]);
        await output.WaitForAsync(2);

        await Assert.That(output.Ids).IsEquivalentTo(["3", "4"]);

        offered.SetResult(true);
        await serving;

        await Assert.That(string.Join(",", Listed(output.To(1)))).IsEqualTo("a_one,b_one");
        await Assert.That(Text(output.To(2))).IsEqualTo("done");
        await Assert.That(asked).IsEqualTo(1);
    }

    [Test]
    public async Task An_offer_check_that_throws_leaves_out_that_toolset_alone() {
        var b = B() with { IsOffered = () => throw new InvalidOperationException("boom") };

        await using var output = await AnswersAsync([A(), b], readOnly: false, Request(1, "tools/list"), Call(2, "b_one"), Call(3, "a_one"));

        await Assert.That(string.Join(",", Listed(output.To(1)))).IsEqualTo("a_one");
        await Assert.That(Text(output.To(2))).IsEqualTo("Error: Unknown tool: b_one");
        await Assert.That(Text(output.To(3))).IsEqualTo("done");
    }

    sealed class Resource : IDisposable {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    [Test]
    public async Task What_a_toolset_holds_open_outlives_its_last_call_and_is_then_disposed() {
        var resource = new Resource();
        var release  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var output = new McpLoopOutput();
        var a = A(async (id, _) => {
            started.SetResult();
            await release.Task;
            return McpResponses.ToolResult(id, resource.Disposed ? "disposed" : "open");
        }) with { Resource = resource };

        var serving = ServeAsync(new StringReader(Call(1, "a_one")), output, [a]);
        await started.Task;
        release.SetResult();
        await serving;

        await Assert.That(Text(output.To(1))).IsEqualTo("open");
        await Assert.That(resource.Disposed).IsTrue();
    }

    [Test]
    public async Task A_read_only_server_lists_and_runs_only_tools_that_read() {
        var ran = false;
        var b = B((id, request) => {
            ran = true;
            return Done(id, request);
        });

        await using var output = await AnswersAsync([A(), b], readOnly: true, Request(1, "tools/list"), Call(2, "b_one"), Call(3, "a_one"));

        await Assert.That(string.Join(",", Listed(output.To(1)))).IsEqualTo("a_one");
        await Assert.That(IsError(output.To(2))).IsTrue();
        await Assert.That(Text(output.To(2))).IsEqualTo("`b_one` is not available: this server is read-only.");
        await Assert.That(Text(output.To(3))).IsEqualTo("done");
        await Assert.That(ran).IsFalse();
    }

    [Test]
    public async Task Two_toolsets_declaring_one_tool_name_do_not_start() {
        await using var output = new McpLoopOutput();
        var twin = new McpToolset("b", [Tool("a_one", reads: true)], Done);

        await Assert.That(async () => await ServeAsync(new StringReader(""), output, [A(), twin])).Throws<ArgumentException>();
    }

    /// <summary>A server with one toolset leaves every call to it, so an unknown tool is answered in its own words.</summary>
    [Test]
    public async Task An_undeclared_tool_reaches_a_lone_toolset_and_is_refused_by_a_server_with_several() {
        await using var alone   = await AnswersAsync([A()], readOnly: false, Call(1, "nope"));
        await using var several = await AnswersAsync([A(), B()], readOnly: false, Call(1, "nope"));

        await Assert.That(Text(alone.To(1))).IsEqualTo("done");
        await Assert.That(Text(several.To(1))).IsEqualTo("Error: Unknown tool: nope");
        await Assert.That(IsError(several.To(1))).IsTrue();
    }

    [Test]
    public async Task Each_call_is_reported_with_its_tool_and_outcome() {
        var calls = new ConcurrentBag<string>();
        await using var output = new McpLoopOutput();
        var failing = B((id, _) => Task.FromResult(McpResponses.ToolResult(id, "no", isError: true)));

        await ServeAsync(new StringReader(string.Join('\n', Call(1, "a_one"), Call(2, "b_one"))), output, [A(), failing],
            toolCalled: (tool, ok, _) => calls.Add($"{tool}:{ok}"));

        await Assert.That(calls).IsEquivalentTo(["a_one:True", "b_one:False"]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Telemetry_events_carry_logged_in(bool loggedIn) {
        var sink      = new RecordingTelemetrySink();
        var startup   = new TelemetryStartup("mcp", "https://kcap.test", "https://signup.example", Suppressed: false, Debug: false);
        var telemetry = McpServerHost.StartTelemetry(startup, Config.Root, TimeProvider.System, loggedIn, () => sink);
        TelemetryTestGuards.AssertEnabled("mcp-server", Config.Root, telemetry);

        telemetry.Funnel.EditionOffered();

        await Assert.That(sink.Events[^1].Properties["logged_in"]!.GetValue<bool>()).IsEqualTo(loggedIn);
    }
}
