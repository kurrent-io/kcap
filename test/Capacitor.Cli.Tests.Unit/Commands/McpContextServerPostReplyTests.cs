using System.Text;
using System.Text.Json;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core.ContextLog;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// post_reply is served only when the launch names it, posts the turn id and text to the bridge and nothing else, and
/// reads each server outcome back to the agent as one sentence.
public sealed class McpContextServerPostReplyTests : IDisposable {
    const string Token  = "0123456789abcdef0123456789abcdef";
    const string TurnId = "6f1c2b4e-0a7d-4d55-9a3e-1c2d3e4f5a6b";
    const string Both   = "read_log,post_reply";

    [TempDir] public required TempDir Tmp { get; init; }

    readonly WireMockServer Bridge = WireMockServer.Start();

    string BridgeUrl => $"http://127.0.0.1:{Bridge.Port}/{Token}";

    public void Dispose() => Bridge.Dispose();

    [Test]
    public async Task Post_reply_is_listed_only_when_named() {
        var readOnly = await ListTools("read_log");
        await Assert.That(readOnly.Select(t => t.GetProperty("name").GetString()!)).IsEquivalentTo(new[] { "read_log" });

        var both = await ListTools(Both);
        await Assert.That(both.Select(t => t.GetProperty("name").GetString()!)).IsEquivalentTo(new[] { "read_log", "post_reply" });

        var postReply = both.Single(t => t.GetProperty("name").GetString() == "post_reply");
        await Assert.That(postReply.GetProperty("inputSchema").GetRawText()).IsEqualTo(JsonMin(ContextServerToolSchemas.PostReplyInput));
        await Assert.That(postReply.GetProperty("description").GetString()).IsEqualTo(ContextServerToolSchemas.PostReplyDescription);
        await Assert.That(postReply.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task The_refusal_declaration_names_the_properties_tools_list_publishes() {
        var published = (await ListTools(Both)).Single(t => t.GetProperty("name").GetString() == "post_reply")
            .GetProperty("inputSchema").GetProperty("properties").EnumerateObject().Select(p => p.Name);
        var declared = McpContextServer.Declaration("post_reply").InputSchema.Properties.Keys;

        await Assert.That(declared).IsEquivalentTo(published);
        await Assert.That(declared).IsEquivalentTo(new[] { "turn_id", "text" });
    }

    [Test]
    public async Task A_call_posts_only_the_turn_id_and_text() {
        Answer(200, """{"outcome":"accepted","detail":null}""");

        await CallTool($$"""{"turn_id":"{{TurnId}}","text":"the answer"}""");

        var request = Bridge.LogEntries.Single().RequestMessage;
        await Assert.That(request.AbsolutePath).IsEqualTo($"/{Token}{ContextServerWire.PostReplyLeaf}");
        using var body = JsonDocument.Parse(request.Body!);
        await Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name)).IsEquivalentTo(new[] { "turn_id", "text" });
        await Assert.That(body.RootElement.GetProperty("turn_id").GetString()).IsEqualTo(TurnId);
        await Assert.That(body.RootElement.GetProperty("text").GetString()).IsEqualTo("the answer");
    }

    [Test]
    public async Task An_agent_id_argument_is_refused_and_nothing_is_posted() {
        Answer(200, """{"outcome":"accepted","detail":null}""");

        var (isError, text) = await CallTool($$"""{"turn_id":"{{TurnId}}","text":"x","agent_id":"agent-m"}""");

        await Assert.That(isError).IsTrue();
        await Assert.That(text).Contains("agent_id");
        await Assert.That(Bridge.LogEntries).IsEmpty();
    }

    [Test]
    [Arguments("""{"text":"x"}""")]
    [Arguments($$"""{"turn_id":"{{TurnId}}"}""")]
    [Arguments("""{"turn_id":"not-a-uuid","text":"x"}""")]
    [Arguments($$"""{"turn_id":"{{TurnId}}","text":7}""")]
    public async Task A_missing_or_malformed_argument_is_refused_and_nothing_is_posted(string arguments) {
        Answer(200, """{"outcome":"accepted","detail":null}""");

        var (isError, _) = await CallTool(arguments);

        await Assert.That(isError).IsTrue();
        await Assert.That(Bridge.LogEntries).IsEmpty();
    }

    [Test]
    [Arguments("accepted",          false, "Your answer was received; it is recorded from your session.")]
    [Arguments("duplicate",         false, "Your answer was already recorded.")]
    [Arguments("turn_not_open",     true,  "That question is closed; nothing was recorded.")]
    [Arguments("not_sent_to_agent", true,  "That turn was not sent to you; nothing was recorded.")]
    [Arguments("too_long",          true,  "Your answer is longer than 65,536 bytes; shorten it and call post_reply again.")]
    [Arguments("empty",             true,  "post_reply refused: the reply is empty; write your answer in text and call post_reply again.")]
    public async Task Each_outcome_reads_as_its_sentence(string outcome, bool error, string sentence) {
        Answer(200, $$"""{"outcome":"{{outcome}}","detail":null}""");

        var (isError, text) = await CallTool($$"""{"turn_id":"{{TurnId}}","text":"x"}""");

        await Assert.That(text).IsEqualTo(sentence);
        await Assert.That(isError).IsEqualTo(error);
    }

    [Test]
    [Arguments(404)]
    [Arguments(503)]
    [Arguments(500)]
    public async Task A_bridge_that_cannot_deliver_says_the_answer_is_read_from_the_transcript(int status) {
        Answer(status, "");

        var (isError, text) = await CallTool($$"""{"turn_id":"{{TurnId}}","text":"x"}""");

        await Assert.That(isError).IsTrue();
        await Assert.That(text).Contains("read from your transcript instead");
    }

    /// The bridge caps the body in bytes, so a heavily escaped answer under the character limit can still be refused there.
    [Test]
    public async Task A_body_too_large_for_the_bridge_reads_as_too_long() {
        Answer(413, "");

        var (isError, text) = await CallTool($$"""{"turn_id":"{{TurnId}}","text":"x"}""");

        await Assert.That(isError).IsTrue();
        await Assert.That(text).IsEqualTo("Your answer is longer than 65,536 bytes; shorten it and call post_reply again.");
    }

    [Test]
    public async Task An_unreachable_bridge_says_the_answer_is_read_from_the_transcript() {
        Bridge.Stop();

        var (isError, text) = await CallTool($$"""{"turn_id":"{{TurnId}}","text":"x"}""");

        await Assert.That(isError).IsTrue();
        await Assert.That(text).Contains("read from your transcript instead");
    }

    void Answer(int status, string body) =>
        Bridge.Given(Request.Create().WithPath($"/{Token}{ContextServerWire.PostReplyLeaf}").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(status).WithBody(body));

    const string ListRequest = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";

    static string CallRequest(string arguments) =>
        $$$"""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"post_reply","arguments":{{{arguments}}}}}""";

    async Task<JsonElement> RunOne(string request, string tools) {
        var output = new StringWriter();
        var exit = await McpContextServer.RunAsync(Tmp.CreateFile("bridge.url", BridgeUrl), tools, new StringReader(request), output);
        await Assert.That(exit).IsEqualTo(0);

        using var doc = JsonDocument.Parse(output.ToString().Trim());
        return doc.RootElement.GetProperty("result").Clone();
    }

    async Task<JsonElement[]> ListTools(string tools) =>
        [.. (await RunOne(ListRequest, tools)).GetProperty("tools").EnumerateArray()];

    async Task<(bool IsError, string Text)> CallTool(string arguments) {
        var result  = await RunOne(CallRequest(arguments), Both);
        var isError = result.TryGetProperty("isError", out var flag) && flag.GetBoolean();
        return (isError, result.GetProperty("content")[0].GetProperty("text").GetString()!);
    }

    static string JsonMin(string json) {
        using var doc = JsonDocument.Parse(json);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) doc.RootElement.WriteTo(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
