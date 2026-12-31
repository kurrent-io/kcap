using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>A <c>tools/call</c> runs alongside the rest of the protocol: a long call holds up neither a
/// later call nor a ping, and every request with an id is answered exactly once.</summary>
public class McpStdioLoopTests {
    static string Call(int id, string tool) => new JsonObject {
        ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = tool },
    }.ToJsonString();

    static string Request(string id, string method) => $$"""{"jsonrpc":"2.0","id":{{id}},"method":{{method}}}""";

    static string Tool(JsonObject request) => request["params"]!["name"]!.GetValue<string>();

    static string Answer(JsonNode id, string? method) =>
        new JsonObject { ["id"] = id.DeepClone(), ["result"] = new JsonObject { ["method"] = method } }.ToJsonString();

    static Task<string> AnswerAsync(JsonNode id, string method, JsonObject request) => Task.FromResult(Answer(id, method));

    static Task Run(string input, McpLoopOutput output, Func<JsonNode, JsonObject, Task<string>> callTool) =>
        McpStdioLoop.RunAsync(new StringReader(input), output, [], callTool, AnswerAsync, "test");

    /// <summary>A session found from the call being answered must be that call's, while another runs beside it.</summary>
    [Test]
    public async Task Each_call_sees_itself_as_the_current_call() {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen    = new ConcurrentDictionary<string, string?>();
        await using var output = new McpLoopOutput();

        await Run(string.Join('\n', Call(1, "slow"), Call(2, "fast")), output, async (id, request) => {
            if (Tool(request) == "slow") await release.Task;
            else release.SetResult();
            seen[Tool(request)] = McpCurrentCall.Value?.Tool;

            return Answer(id, null);
        });

        await Assert.That(seen["slow"]).IsEqualTo("slow");
        await Assert.That(seen["fast"]).IsEqualTo("fast");
        await Assert.That(McpCurrentCall.Value).IsNull();
    }

    [Test]
    public async Task A_long_call_holds_up_neither_a_later_call_nor_a_ping() {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var output = new McpLoopOutput();
        var input = string.Join('\n', Call(1, "slow"), Call(2, "fast"), Request("3", "\"ping\""));

        var loop = Run(input, output, (id, request) =>
            Tool(request) == "slow" ? release.Task : Task.FromResult(Answer(id, "tools/call")));
        await output.WaitForAsync(2);

        await Assert.That(output.Ids).IsEquivalentTo(["2", "3"]);
        await Assert.That(loop.IsCompleted).IsFalse();

        release.SetResult(Answer(1, "tools/call"));
        await loop;

        await Assert.That(output.Ids.Last()).IsEqualTo("1");
    }

    [Test]
    public async Task Calls_in_arrival_order_run_one_at_a_time_while_a_ping_is_still_answered() {
        var release     = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started     = new ConcurrentQueue<string>();
        await using var output = new McpLoopOutput();
        var input = string.Join('\n', Call(1, "slow"), Call(2, "fast"), Request("3", "\"ping\""));

        var loop = McpStdioLoop.RunAsync(new StringReader(input), output, [], (id, request) => {
            started.Enqueue(Tool(request));
            if (Tool(request) != "slow") return Task.FromResult(Answer(id, "tools/call"));

            slowStarted.SetResult();
            return release.Task;
        }, AnswerAsync, "test", McpStdioLoop.InArrivalOrder);
        await slowStarted.Task;
        await output.WaitForAsync(1);

        await Assert.That(string.Join(",", output.Ids)).IsEqualTo("3");
        await Assert.That(string.Join(",", started)).IsEqualTo("slow");

        release.SetResult(Answer(1, "tools/call"));
        await loop;

        await Assert.That(string.Join(",", output.Ids)).IsEqualTo("3,1,2");
    }

    [Test]
    public async Task Calls_sharing_a_key_run_in_arrival_order_while_other_keys_run_alongside() {
        var release     = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstHeld   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started     = new ConcurrentQueue<string>();
        await using var output = new McpLoopOutput();
        var input = string.Join('\n', Call(1, "a-first"), Call(2, "a-second"), Call(3, "b"));

        var loop = McpStdioLoop.RunAsync(new StringReader(input), output, [], (id, request) => {
            started.Enqueue(Tool(request));
            if (Tool(request) != "a-first") return Task.FromResult(Answer(id, "tools/call"));

            firstHeld.SetResult();
            return release.Task;
        }, AnswerAsync, "test", request => Tool(request)[..1]);
        await firstHeld.Task;
        await output.WaitForAsync(1);

        await Assert.That(string.Join(",", output.Ids)).IsEqualTo("3");
        await Assert.That(started).DoesNotContain("a-second");

        release.SetResult(Answer(1, "tools/call"));
        await loop;

        await Assert.That(string.Join(",", output.Ids)).IsEqualTo("3,1,2");
    }

    /// <summary>A call whose order key cannot be read cannot be placed in order, so it is refused as an invalid
    /// request rather than run alongside the call it should have waited for.</summary>
    [Test]
    public async Task A_call_whose_order_key_cannot_be_read_is_refused_and_the_loop_serves_on() {
        await using var output = new McpLoopOutput();
        var ran = 0;
        // A duplicated key nested in arguments throws when the order key first reads it.
        var input = string.Join('\n',
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"x","arguments":{"a":1,"a":2}}}""",
            Request("2", "\"ping\""));

        await McpStdioLoop.RunAsync(new StringReader(input), output, [], (id, _) => {
                Interlocked.Increment(ref ran);
                return Task.FromResult(Answer(id, "tools/call"));
            },
            AnswerAsync, "test",
            request => ((request["params"] as JsonObject)?["arguments"] as JsonObject)?["a"]?.ToJsonString());

        var refused = output.All.Single(r => r["id"]!.ToJsonString() == "1");
        await Assert.That(refused["error"]!["code"]!.GetValue<int>()).IsEqualTo(-32600);
        await Assert.That(ran).IsEqualTo(0);
        await Assert.That(output.Ids).Contains("2");
    }

    static readonly McpTool[] Filtered = [
        new("list", "Lists.", new("object", new() { ["repo"] = new("string", "A repo."), ["limit"] = new("integer", "A cap.") }, []),
            McpToolAnnotations.Read),
    ];

    static string CallWith(int id, string tool, string arguments) =>
        $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}}}""";

    /// <summary>An argument the tool does not declare would be dropped, and a dropped filter reads as an applied one, so
    /// the call is refused before the tool runs, naming what it was passed and what it takes. A declared-only call, and
    /// a call to a tool the list does not hold, reach the server as before.</summary>
    [Test]
    public async Task A_call_passing_an_argument_its_tool_does_not_declare_is_refused_before_it_runs() {
        await using var output = new McpLoopOutput();
        var ran = new ConcurrentBag<string>();
        var input = string.Join('\n',
            CallWith(1, "list", """{"repo":"a/b","from":"2026-01-01","to":"2026-02-01"}"""),
            CallWith(2, "list", """{"repo":"a/b","limit":5}"""),
            CallWith(3, "other", """{"anything":1}"""));

        await McpStdioLoop.RunAsync(new StringReader(input), output, Filtered, (id, _) => {
                ran.Add(id.ToJsonString());
                return Task.FromResult(Answer(id, "tools/call"));
            },
            AnswerAsync, "test");

        var refused = output.All.Single(r => r["id"]!.ToJsonString() == "1")["result"]!;
        await Assert.That(refused["isError"]!.GetValue<bool>()).IsTrue();
        await Assert.That(refused["content"]![0]!["text"]!.GetValue<string>())
            .IsEqualTo("list does not take from, to: it takes repo, limit. Nothing was done.");
        await Assert.That(ran).IsEquivalentTo(new[] { "2", "3" });
    }

    /// <summary>A duplicated key cannot be read as a set of names, so the check leaves the call to the tool's own
    /// handler rather than answering it as an internal error.</summary>
    [Test]
    public async Task A_call_whose_arguments_repeat_a_key_still_reaches_its_tool() {
        await using var output = new McpLoopOutput();
        var ran = 0;

        await McpStdioLoop.RunAsync(new StringReader(CallWith(1, "list", """{"repo":"a","repo":"b"}""")), output, Filtered,
            (id, _) => {
                Interlocked.Increment(ref ran);
                return Task.FromResult(Answer(id, "tools/call"));
            },
            AnswerAsync, "test");

        await Assert.That(ran).IsEqualTo(1);
        await Assert.That(output.All.Single()["error"]).IsNull();
    }

    /// Yields its lines, then fails the next read as a broken stdin would.
    sealed class FailingReader(params string[] lines) : TextReader {
        int _next;

        public override Task<string?> ReadLineAsync() =>
            _next < lines.Length ? Task.FromResult<string?>(lines[_next++]) : Task.FromException<string?>(new IOException("stdin broke"));
    }

    [Test]
    public async Task A_failing_read_still_waits_for_the_call_in_flight_before_failing() {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var output = new McpLoopOutput();

        var loop = McpStdioLoop.RunAsync(new FailingReader(Call(1, "slow")), output, [], (_, _) => release.Task,
            AnswerAsync, "test");
        await Task.Delay(50);

        await Assert.That(loop.IsCompleted).IsFalse();

        release.SetResult(Answer(1, "tools/call"));

        await Assert.That(async () => await loop).Throws<IOException>();
        await Assert.That(string.Join(",", output.Ids)).IsEqualTo("1");
    }

    [Test]
    public async Task A_call_that_throws_is_answered_with_an_internal_error_and_the_loop_serves_on() {
        await using var output = new McpLoopOutput();
        var input = string.Join('\n', Call(1, "broken"), Request("2", "\"ping\""));

        await Run(input, output, (_, _) => throw new InvalidOperationException("boom"));

        var error = output.All.Single(r => r["id"]!.ToJsonString() == "1");
        await Assert.That(error["error"]!["code"]!.GetValue<int>()).IsEqualTo(-32603);
        await Assert.That(error.ToJsonString()).DoesNotContain("boom");
        await Assert.That(output.Ids).Contains("2");
    }

    [Test]
    public async Task Notifications_and_unreadable_lines_get_no_answer() {
        // A duplicated key surfaces on the first property read, not in Parse.
        await using var output = new McpLoopOutput();
        var input = string.Join('\n',
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            "not json",
            "[1,2]",
            """{"jsonrpc":"2.0","id":1,"id":2,"method":"ping"}""",
            "",
            Request("\"a\"", "\"ping\""));

        await Run(input, output, (_, _) => throw new InvalidOperationException("no call expected"));

        await Assert.That(output.All.Single()["id"]!.GetValue<string>()).IsEqualTo("a");
    }

    [Test]
    [Arguments("""{"jsonrpc":"2.0","id":1,"method":42}""")]
    [Arguments("""{"jsonrpc":"2.0","id":1,"method":null}""")]
    [Arguments("""{"jsonrpc":"2.0","id":1}""")]
    public async Task A_request_whose_method_is_missing_or_not_a_string_is_invalid(string request) {
        await using var output = new McpLoopOutput();

        await Run(request, output, (_, _) => throw new InvalidOperationException("no call expected"));

        await Assert.That(output.To(1)["error"]!["code"]!.GetValue<int>()).IsEqualTo(-32600);
    }

    [Test]
    public async Task A_held_tools_list_holds_up_neither_a_ping_nor_a_call() {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var output = new McpLoopOutput();
        var input = string.Join('\n', Request("1", "\"tools/list\""), Request("2", "\"ping\""), Call(3, "fast"));

        var loop = McpStdioLoop.RunAsync(new StringReader(input), output, [], (id, _) => Task.FromResult(Answer(id, "tools/call")),
            (id, method, _) => method == "tools/list" ? release.Task : Task.FromResult(Answer(id, method)), "test");
        await output.WaitForAsync(2);

        await Assert.That(output.Ids).IsEquivalentTo(["2", "3"]);

        release.SetResult(Answer(1, "tools/list"));
        await loop;

        await Assert.That(output.Ids.Last()).IsEqualTo("1");
    }

    [Test]
    public async Task A_tools_list_that_throws_is_answered_with_an_internal_error_and_the_loop_serves_on() {
        await using var output = new McpLoopOutput();
        var input = string.Join('\n', Request("1", "\"tools/list\""), Request("2", "\"ping\""));

        await McpStdioLoop.RunAsync(new StringReader(input), output, [], (_, _) => throw new InvalidOperationException("no call expected"),
            (id, method, _) => method == "tools/list" ? throw new InvalidOperationException("boom") : Task.FromResult(Answer(id, method)), "test");

        await Assert.That(output.To(1)["error"]!["code"]!.GetValue<int>()).IsEqualTo(-32603);
        await Assert.That(output.Ids).Contains("2");
    }

    /// <summary>A request the server sends mid-call goes out on the same writer, and the client's answer to it reaches
    /// the waiting call instead of being answered back.</summary>
    [Test]
    public async Task A_client_answer_completes_the_request_the_server_sent() {
        await using var output = new McpLoopOutput();
        var input  = new McpLoopInput();
        var client = new McpClientRequests();

        var loop = McpStdioLoop.RunAsync(input, output, [], async (id, _) => {
            var answer = await client.SendAsync("elicitation/create", new JsonObject { ["message"] = "Share?" }, CancellationToken.None);

            return Answer(id, answer?["action"]?.GetValue<string>());
        }, AnswerAsync, "test", client: client);

        input.Add(Call(1, "ask"));
        await output.WaitForAsync(1);

        var sent = output.All[0];
        await Assert.That(sent["method"]!.GetValue<string>()).IsEqualTo("elicitation/create");

        input.Add(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = sent["id"]!.DeepClone(), ["result"] = new JsonObject { ["action"] = "accept" } }.ToJsonString());
        await output.WaitForAsync(2);
        input.End();
        await loop;

        await Assert.That(output.All.Count).IsEqualTo(2);
        await Assert.That(output.All[1]["id"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(output.All[1]["result"]!["method"]!.GetValue<string>()).IsEqualTo("accept");
    }
}
