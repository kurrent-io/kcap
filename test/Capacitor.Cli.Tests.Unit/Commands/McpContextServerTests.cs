using System.Collections;
using System.Text;
using System.Text.Json;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core.ContextLog;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Tests.Unit.Commands;

public sealed class McpContextServerTests : IDisposable {
    const string Token = "0123456789abcdef0123456789abcdef";

    [TempDir] public required TempDir Tmp { get; init; }

    readonly WireMockServer Bridge = WireMockServer.Start();

    string BridgeUrl => $"http://127.0.0.1:{Bridge.Port}/{Token}";

    string LastBody => Bridge.LogEntries[^1].RequestMessage.Body!;

    public void Dispose() => Bridge.Dispose();

    [Test]
    public async Task Tools_list_is_the_pinned_schema() {
        var tool = (await ListTools("read_log")).Single();
        await Assert.That(tool.GetProperty("name").GetString()).IsEqualTo("read_log");
        await Assert.That(tool.GetProperty("description").GetString()).IsEqualTo(ContextServerToolSchemas.ReadLogDescription);
        await Assert.That(tool.GetProperty("inputSchema").GetRawText()).IsEqualTo(JsonMin(ContextServerToolSchemas.ReadLogInput));
    }

    /// <summary>The loop refuses an argument the declaration lacks, so a property published in tools/list but missing
    /// there would be refused as stray.</summary>
    [Test]
    public async Task The_refusal_declaration_names_the_properties_tools_list_publishes() {
        var published = (await ListTools("read_log")).Single().GetProperty("inputSchema").GetProperty("properties")
            .EnumerateObject().Select(p => p.Name);
        var declared = McpContextServer.Declaration("read_log").InputSchema.Properties.Keys;

        await Assert.That(declared).IsEquivalentTo(published);
        await Assert.That(declared).IsEquivalentTo(new[] { "from", "to", "filter" });
    }

    [Test]
    public async Task An_unknown_tool_name_in_the_env_is_skipped() {
        var tools = await ListTools("read_log,write_log");
        await Assert.That(tools.Select(t => t.GetProperty("name").GetString()!)).IsEquivalentTo(new[] { "read_log" });
    }

    [Test]
    [Arguments("http://10.0.0.1:1/t")]
    [Arguments("https://127.0.0.1:1/t")]
    [Arguments(null)]
    public async Task A_non_loopback_bridge_exits_2(string? url) {
        var output = new StringWriter();
        var exit = await McpContextServer.RunAsync(
            url is null ? Tmp.PathTo("absent.url") : WriteBridgeFile(url), "read_log",
            new StringReader(CallRequest("read_log", "{}")), output);

        await Assert.That(exit).IsEqualTo(2);
        await Assert.That(output.ToString()).IsEmpty();
    }

    [Test]
    public async Task A_bridge_path_that_is_not_a_bare_token_exits_2() {
        var output = new StringWriter();
        var exit = await McpContextServer.RunAsync(
            WriteBridgeFile($"{BridgeUrl}/extra"), "read_log", new StringReader(CallRequest("read_log", "{}")), output);

        await Assert.That(exit).IsEqualTo(2);
        await Assert.That(Bridge.LogEntries).IsEmpty();
    }

    [Test]
    [NotInParallel]
    public async Task A_respawned_server_reads_the_same_bridge_file() {
        var path = WriteBridgeFile(BridgeUrl);

        var first  = await McpContextServer.RunAsync(path, "read_log", new StringReader(ListRequest), new StringWriter());
        var second = await McpContextServer.RunAsync(path, "read_log", new StringReader(ListRequest), new StringWriter());

        await Assert.That((first, second)).IsEqualTo((0, 0));
        var environment = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().Select(e => e.Value as string);
        await Assert.That(environment.Any(v => v is not null && v.Contains(Token, StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task A_call_posts_from_to_and_filter() {
        AnswerOk();

        await CallTool("read_log", """{"from":"5","to":"9","filter":{"kinds":["agent_message"]}}""");

        await Assert.That(Bridge.LogEntries[^1].RequestMessage.AbsolutePath).IsEqualTo($"/{Token}{ContextServerWire.ReadLogLeaf}");
        using var body = JsonDocument.Parse(LastBody);
        await Assert.That(body.RootElement.GetProperty("from").GetString()).IsEqualTo("5");
        await Assert.That(body.RootElement.GetProperty("to").GetString()).IsEqualTo("9");
        await Assert.That(body.RootElement.GetProperty("filter").GetProperty("kinds")[0].GetString()).IsEqualTo("agent_message");
    }

    [Test]
    public async Task A_stray_key_inside_filter_is_dropped_not_refused() {
        AnswerOk();

        var (isError, _) = await CallTool("read_log", """{"filter":{"kinds":["agent_message"],"agent_id":"spoof"}}""");

        await Assert.That(isError).IsFalse();
        using var body = JsonDocument.Parse(LastBody);
        var filter = body.RootElement.GetProperty("filter");
        await Assert.That(filter.GetProperty("kinds")[0].GetString()).IsEqualTo("agent_message");
        await Assert.That(filter.TryGetProperty("agent_id", out _)).IsFalse();
        await Assert.That(LastBody).DoesNotContain("spoof");
    }

    [Test]
    public async Task A_stray_argument_is_refused_and_nothing_is_posted() {
        AnswerOk();

        var (isError, text) = await CallTool("read_log", """{"from":"5","agent_id":"spoof"}""");

        await Assert.That(isError).IsTrue();
        await Assert.That(text).Contains("agent_id");
        await Assert.That(Bridge.LogEntries).IsEmpty();
    }

    [Test]
    public async Task A_bad_cursor_outcome_is_a_tool_error() {
        Answer(200, """{"outcome":"bad_cursor","text":"","next_from":null,"through":"0","truncated":false}""");

        var (isError, text) = await CallTool("read_log", """{"from":"x"}""");

        await Assert.That(isError).IsTrue();
        await Assert.That(text).Contains("bad_cursor");
    }

    [Test]
    public async Task A_404_from_the_bridge_says_the_log_is_not_available() {
        Answer(404, "");

        var (isError, text) = await CallTool("read_log", "{}");

        await Assert.That(isError).IsTrue();
        await Assert.That(text).Contains("not available to this agent");
    }

    [Test]
    public async Task An_ok_read_is_the_text_then_its_cursor_footer() {
        Answer(200, """{"outcome":"ok","text":"alice: hi","next_from":"9","through":"12","truncated":true}""");

        var (isError, text) = await CallTool("read_log", "{}");

        await Assert.That(isError).IsFalse();
        await Assert.That(text).IsEqualTo("alice: hi\n\nnext_from: 9\nthrough: 12\ntruncated");
    }

    [Test]
    public async Task A_tool_missing_from_the_env_is_not_served() {
        AnswerOk();

        var (isError, _) = await CallTool("read_log", "{}", tools: "write_log");

        await Assert.That(isError).IsTrue();
        await Assert.That(Bridge.LogEntries).IsEmpty();
    }

    void AnswerOk() => Answer(200, """{"outcome":"ok","text":"","next_from":null,"through":"0","truncated":false}""");

    void Answer(int status, string body) =>
        Bridge.Given(Request.Create().WithPath($"/{Token}{ContextServerWire.ReadLogLeaf}").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(status).WithBody(body));

    string WriteBridgeFile(string url) => Tmp.CreateFile("bridge.url", url);

    const string ListRequest = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";

    static string CallRequest(string name, string arguments) =>
        $$$"""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"{{{name}}}","arguments":{{{arguments}}}}}""";

    async Task<JsonElement> RunOne(string request, string tools) {
        var output = new StringWriter();
        var exit = await McpContextServer.RunAsync(WriteBridgeFile(BridgeUrl), tools, new StringReader(request), output);
        await Assert.That(exit).IsEqualTo(0);

        using var doc = JsonDocument.Parse(output.ToString().Trim());
        return doc.RootElement.GetProperty("result").Clone();
    }

    async Task<JsonElement[]> ListTools(string tools) =>
        [.. (await RunOne(ListRequest, tools)).GetProperty("tools").EnumerateArray()];

    async Task<(bool IsError, string Text)> CallTool(string name, string arguments, string tools = "read_log") {
        var result = await RunOne(CallRequest(name, arguments), tools);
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
