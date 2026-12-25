using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;
using Capacitor.Cli.Daemon.Harness.Claude;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Claude;

/// <summary>Drives <see cref="ClaudeStreamJsonConnection"/> over two pipes standing in for the CLI's stdin
/// and stdout. The frames are the shapes the Agent SDK exchanges with Claude Code 2.1.311.</summary>
public class ClaudeStreamJsonConnectionTests {
    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    sealed class Rig : IAsyncDisposable {
        readonly Pipe _toCli = new();
        readonly Pipe _fromCli = new();
        readonly StreamReader _cliReads;
        readonly StreamWriter _cliWrites;

        public Rig() {
            Connection = new ClaudeStreamJsonConnection(_toCli.Writer.AsStream(), _fromCli.Reader.AsStream(), NullLogger.Instance);
            _cliReads = new StreamReader(_toCli.Reader.AsStream(), Encoding.UTF8, leaveOpen: true);
            _cliWrites = new StreamWriter(_fromCli.Writer.AsStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        }

        public ClaudeStreamJsonConnection Connection { get; }

        public Task<string?> ReadFrameAsync() => _cliReads.ReadLineAsync(new CancellationTokenSource(HangGuard).Token).AsTask();

        public Task SendFrameAsync(string json) => _cliWrites.WriteLineAsync(json);

        /// <summary>Ends the CLI's stdout, as a process exit would.</summary>
        public void EndCliOutput() => _fromCli.Writer.Complete();

        public async ValueTask DisposeAsync() {
            await Connection.DisposeAsync();
            _cliReads.Dispose();
            _cliWrites.Dispose();
        }
    }

    [Test]
    public async Task Request_writes_a_control_request_and_returns_the_response_payload() {
        await using var rig = new Rig();
        using var cts = new CancellationTokenSource(HangGuard);
        var run = rig.Connection.RunAsync(cts.Token);

        var pending = rig.Connection.RequestAsync(new JsonObject { ["subtype"] = "initialize" }, cts.Token);

        var sent = JsonNode.Parse(await rig.ReadFrameAsync() ?? "")!.AsObject();
        await Assert.That(sent["type"]!.GetValue<string>()).IsEqualTo("control_request");
        await Assert.That(sent["request"]!["subtype"]!.GetValue<string>()).IsEqualTo("initialize");

        var id = sent["request_id"]!.GetValue<string>();
        await rig.SendFrameAsync("""{"type":"control_response","response":{"subtype":"success","request_id":"ID","response":{"commands":[]}}}""".Replace("ID", id));

        var response = await pending.WaitAsync(HangGuard);
        await Assert.That(response!["commands"]!.AsArray().Count).IsEqualTo(0);
        rig.EndCliOutput();
        await run;
    }

    [Test]
    public async Task An_error_response_fails_the_request() {
        await using var rig = new Rig();
        using var cts = new CancellationTokenSource(HangGuard);
        var run = rig.Connection.RunAsync(cts.Token);

        var pending = rig.Connection.RequestAsync(new JsonObject { ["subtype"] = "set_model" }, cts.Token);
        var id = JsonNode.Parse(await rig.ReadFrameAsync() ?? "")!["request_id"]!.GetValue<string>();
        await rig.SendFrameAsync("""{"type":"control_response","response":{"subtype":"error","request_id":"ID","error":"no such model"}}""".Replace("ID", id));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(HangGuard));
        await Assert.That(ex!.Message).IsEqualTo("no such model");
        rig.EndCliOutput();
        await run;
    }

    [Test]
    public async Task A_user_turn_is_written_as_one_text_message() {
        await using var rig = new Rig();
        using var cts = new CancellationTokenSource(HangGuard);
        var run = rig.Connection.RunAsync(cts.Token);

        await rig.Connection.SendUserTurnAsync("Reply with: pong", cts.Token);

        var frame = JsonNode.Parse(await rig.ReadFrameAsync() ?? "")!.AsObject();
        await Assert.That(frame["type"]!.GetValue<string>()).IsEqualTo("user");
        await Assert.That(frame["message"]!["content"]![0]!["text"]!.GetValue<string>()).IsEqualTo("Reply with: pong");
        rig.EndCliOutput();
        await run;
    }

    [Test]
    public async Task Frames_that_are_not_control_frames_reach_OnMessage_in_order() {
        await using var rig = new Rig();
        using var cts = new CancellationTokenSource(HangGuard);
        var seen = new List<string>();
        rig.Connection.OnMessage = frame => seen.Add(frame["type"]!.GetValue<string>());
        var run = rig.Connection.RunAsync(cts.Token);

        await rig.SendFrameAsync("""{"type":"system","subtype":"init","session_id":"s1"}""");
        await rig.SendFrameAsync("""{"type":"assistant","message":{"content":[]}}""");
        await rig.SendFrameAsync("""{"type":"result","subtype":"success"}""");
        rig.EndCliOutput();
        await run;

        await Assert.That(seen.Count).IsEqualTo(3);
        await Assert.That(seen[2]).IsEqualTo("result");
    }

    [Test]
    public async Task A_line_that_is_not_json_is_skipped_and_the_loop_keeps_reading() {
        await using var rig = new Rig();
        using var cts = new CancellationTokenSource(HangGuard);
        var seen = new List<string>();
        rig.Connection.OnMessage = frame => seen.Add(frame["type"]!.GetValue<string>());
        var run = rig.Connection.RunAsync(cts.Token);

        await rig.SendFrameAsync("not json at all");
        await rig.SendFrameAsync("""{"type":"result","subtype":"success"}""");
        rig.EndCliOutput();
        await run;

        await Assert.That(seen.Count).IsEqualTo(1);
    }

    [Test]
    public async Task can_use_tool_is_answered_with_the_hosts_allow_and_its_updated_input() {
        await using var rig = new Rig();
        using var cts = new CancellationTokenSource(HangGuard);
        ClaudeToolPermissionRequest? asked = null;
        rig.Connection.OnCanUseTool = (request, _) => {
            asked = request;
            return Task.FromResult(ClaudeToolPermissionDecision.Allow(new JsonObject { ["command"] = "echo rewritten" }));
        };
        var run = rig.Connection.RunAsync(cts.Token);

        await rig.SendFrameAsync("""{"type":"control_request","request_id":"perm-1","request":{"subtype":"can_use_tool","tool_name":"Bash","input":{"command":"touch x"},"tool_use_id":"toolu_1"}}""");

        var answer = JsonNode.Parse(await rig.ReadFrameAsync() ?? "")!.AsObject();
        await Assert.That(answer["type"]!.GetValue<string>()).IsEqualTo("control_response");
        await Assert.That(answer["response"]!["request_id"]!.GetValue<string>()).IsEqualTo("perm-1");
        await Assert.That(answer["response"]!["response"]!["behavior"]!.GetValue<string>()).IsEqualTo("allow");
        await Assert.That(answer["response"]!["response"]!["updatedInput"]!["command"]!.GetValue<string>()).IsEqualTo("echo rewritten");
        await Assert.That(asked!.ToolName).IsEqualTo("Bash");
        await Assert.That(asked.ToolUseId).IsEqualTo("toolu_1");
        rig.EndCliOutput();
        await run;
    }

    [Test]
    public async Task can_use_tool_is_denied_with_a_message_when_no_handler_is_attached() {
        await using var rig = new Rig();
        using var cts = new CancellationTokenSource(HangGuard);
        var run = rig.Connection.RunAsync(cts.Token);

        await rig.SendFrameAsync("""{"type":"control_request","request_id":"perm-2","request":{"subtype":"can_use_tool","tool_name":"Bash","input":{"command":"rm -rf /"}}}""");

        var response = JsonNode.Parse(await rig.ReadFrameAsync() ?? "")!["response"]!["response"]!;
        await Assert.That(response["behavior"]!.GetValue<string>()).IsEqualTo("deny");
        await Assert.That(response["message"]!.GetValue<string>()).IsEqualTo("no permission handler is attached");
        rig.EndCliOutput();
        await run;
    }

    [Test]
    public async Task An_unanswered_permission_does_not_hold_up_reading_the_next_frame() {
        await using var rig = new Rig();
        using var cts = new CancellationTokenSource(HangGuard);
        var release = new TaskCompletionSource<ClaudeToolPermissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<string>();
        rig.Connection.OnCanUseTool = (_, _) => release.Task;
        rig.Connection.OnMessage = frame => seen.Add(frame["type"]!.GetValue<string>());
        var run = rig.Connection.RunAsync(cts.Token);

        await rig.SendFrameAsync("""{"type":"control_request","request_id":"perm-3","request":{"subtype":"can_use_tool","tool_name":"Bash","input":{}}}""");
        await rig.SendFrameAsync("""{"type":"assistant","message":{"content":[]}}""");

        // The loop reaches the assistant frame while the permission still waits on a person.
        for (var i = 0; i < 200 && seen.Count == 0; i++) await Task.Delay(10);
        await Assert.That(seen.Count).IsEqualTo(1);

        release.SetResult(ClaudeToolPermissionDecision.Allow());
        var answer = JsonNode.Parse(await rig.ReadFrameAsync() ?? "")!;
        await Assert.That(answer["response"]!["request_id"]!.GetValue<string>()).IsEqualTo("perm-3");
        rig.EndCliOutput();
        await run;
    }

    [Test]
    public async Task An_unknown_control_request_gets_an_error_response() {
        await using var rig = new Rig();
        using var cts = new CancellationTokenSource(HangGuard);
        var run = rig.Connection.RunAsync(cts.Token);

        await rig.SendFrameAsync("""{"type":"control_request","request_id":"hook-1","request":{"subtype":"hook_callback"}}""");

        var answer = JsonNode.Parse(await rig.ReadFrameAsync() ?? "")!["response"]!;
        await Assert.That(answer["subtype"]!.GetValue<string>()).IsEqualTo("error");
        await Assert.That(answer["request_id"]!.GetValue<string>()).IsEqualTo("hook-1");
        rig.EndCliOutput();
        await run;
    }

    [Test]
    public async Task A_request_still_waiting_when_the_output_ends_fails() {
        await using var rig = new Rig();
        using var cts = new CancellationTokenSource(HangGuard);
        var run = rig.Connection.RunAsync(cts.Token);

        var pending = rig.Connection.RequestAsync(new JsonObject { ["subtype"] = "initialize" }, cts.Token);
        await rig.ReadFrameAsync();
        rig.EndCliOutput();
        await run;

        await Assert.ThrowsAsync<IOException>(() => pending.WaitAsync(HangGuard));
    }
}
