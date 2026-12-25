using System.Diagnostics;
using System.Text.Json.Nodes;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Tests.Integration;

/// <summary>Runs the built kcap export command against a WireMock trajectory API and checks
/// pagination, tree export, redaction, and the OpenAI JSONL message shape end to end.</summary>
public class OpenAiMessagesExportIntegrationTests : IDisposable {
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }
    [TempConfigRoot]  public required TempConfigRoot  Config  { get; init; }
    [TempDir]         public required TempDir         Tmp     { get; init; }

    readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(params string[] args) {
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));

        var psi = KcapProcess.StartInfo(Daemons.Store, Config.Root, args);
        psi.WorkingDirectory = Tmp.Path;
        psi.Environment["KCAP_URL"] = _server.Url!;
        psi.Environment["KCAP_SESSION_ID"] = "";
        psi.Environment["CODEX_THREAD_ID"] = "";

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start kcap process");
        proc.StandardInput.Close();
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await stdout, await stderr);
    }

    [Test]
    public async Task Export_openai_tree_paginates_redacts_and_writes_standard_jsonl() {
        const string rootId = "sess-openai";
        const string summary = """{"session_id":"sess-openai","vendor":"claude","title":"Integration export"}""";
        const string pageOne = """
            {"last_event_number":8,"next_from":3,"events":[
              {"event_number":1,"event_type":"UserMessageReceived","timestamp":"2026-01-01T00:00:00Z","payload":{"content":"Fix it Alice Example"}},
              {"event_number":2,"event_type":"AssistantToolCallsGenerated","timestamp":"2026-01-01T00:00:01Z","payload":{"tool_calls":[
                {"call_id":"a","tool_name":"Read","arguments":{"path":"a.cs","note":"Alice Example"}}
              ]}},
              {"event_number":3,"event_type":"AssistantToolCallsGenerated","timestamp":"2026-01-01T00:00:02Z","payload":{"tool_calls":[
                {"call_id":"b","tool_name":"Read","arguments":{}}
              ]}}
            ]}
            """;
        const string pageTwo = """
            {"last_event_number":8,"next_from":null,"events":[
              {"event_number":4,"event_type":"ToolResultReceived","timestamp":"2026-01-01T00:00:03Z","payload":{"call_id":"a","result":"contents"}},
              {"event_number":5,"event_type":"ToolResultReceived","timestamp":"2026-01-01T00:00:04Z","payload":{"call_id":"b","result":"other"}},
              {"event_number":6,"event_type":"AssistantTextGenerated","timestamp":"2026-01-01T00:00:05Z","payload":{"content":"Done"}},
              {"event_number":7,"event_type":"SubagentStarted","timestamp":"2026-01-01T00:00:06Z","payload":{"agent_id":"child"}},
              {"event_number":8,"event_type":"SubagentCompleted","timestamp":"2026-01-01T00:00:07Z","payload":{"agent_id":"child"}}
            ]}
            """;
        const string childPage = """
            {"last_event_number":2,"next_from":null,"events":[
              {"event_number":1,"event_type":"UserMessageReceived","timestamp":"2026-01-01T00:00:00Z","payload":{"content":"Child Alice Example"}},
              {"event_number":2,"event_type":"AssistantTextGenerated","timestamp":"2026-01-01T00:00:01Z","payload":{"content":"Child done"}}
            ]}
            """;

        _server.Given(Request.Create().WithPath($"/api/sessions/{rootId}/summary").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody(summary));
        _server.Given(Request.Create().WithPath($"/api/sessions/{rootId}/events").WithParam("from", "0").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody(pageOne));
        _server.Given(Request.Create().WithPath($"/api/sessions/{rootId}/events").WithParam("from", "3").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody(pageTwo));
        _server.Given(Request.Create().WithPath($"/api/sessions/{rootId}/agents/child/events").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody(childPage));

        var values = Tmp.CreateFile("values.txt", "Alice Example\n");
        var destination = Tmp.PathTo("messages.jsonl");

        var result = await RunAsync("export", rootId, "--format", "openai", "--output", destination, "--redact-values", values);

        await Assert.That(result.ExitCode).IsEqualTo(0);
        await Assert.That(result.StdOut).Contains("Exported OpenAI messages JSONL");
        var lines = await File.ReadAllLinesAsync(destination);
        await Assert.That(lines.Length).IsEqualTo(2);
        var text = await File.ReadAllTextAsync(destination);
        await Assert.That(text.Contains("Alice Example", StringComparison.Ordinal)).IsFalse();

        var rootDocument = JsonNode.Parse(lines[0])!;
        var root = rootDocument["messages"]!.AsArray();
        await Assert.That(root.Count).IsEqualTo(5);
        await Assert.That(root[0]!["role"]!.GetValue<string>()).IsEqualTo("user");
        await Assert.That(root[0]!["content"]!.GetValue<string>()).IsEqualTo("Fix it [REDACTED-VALUE]");
        await Assert.That(root[1]!["role"]!.GetValue<string>()).IsEqualTo("assistant");
        await Assert.That(root[1]!["content"]).IsNull();
        await Assert.That(root[1]!["tool_calls"]!.AsArray().Count).IsEqualTo(2);
        await Assert.That(root[1]!["tool_calls"]![0]!["id"]!.GetValue<string>()).IsEqualTo("a");
        var arguments = JsonNode.Parse(root[1]!["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>()!)!;
        await Assert.That(arguments["note"]!.GetValue<string>()).IsEqualTo("[REDACTED-VALUE]");
        await Assert.That(root[1]!["tool_calls"]![1]!["id"]!.GetValue<string>()).IsEqualTo("b");
        await Assert.That(root[2]!["role"]!.GetValue<string>()).IsEqualTo("tool");
        await Assert.That(root[2]!.AsObject().Select(pair => pair.Key)).IsEquivalentTo(["role", "tool_call_id", "content"]);
        await Assert.That(root[2]!["tool_call_id"]!.GetValue<string>()).IsEqualTo("a");
        await Assert.That(root[3]!["role"]!.GetValue<string>()).IsEqualTo("tool");
        await Assert.That(root[3]!["tool_call_id"]!.GetValue<string>()).IsEqualTo("b");
        await Assert.That(root[4]!["content"]!.GetValue<string>()).IsEqualTo("Done");
        var tools = rootDocument["tools"]!.AsArray();
        await Assert.That(tools.Count).IsEqualTo(1);
        await Assert.That(tools[0]!["function"]!["name"]!.GetValue<string>()).IsEqualTo("Read");

        var child = JsonNode.Parse(lines[1])!["messages"]!.AsArray();
        await Assert.That(child.Count).IsEqualTo(2);
        await Assert.That(child[0]!["content"]!.GetValue<string>()).IsEqualTo("Child [REDACTED-VALUE]");
        await Assert.That(child[1]!["content"]!.GetValue<string>()).IsEqualTo("Child done");

        await Assert.That(_server.FindLogEntries(Request.Create().WithPath($"/api/sessions/{rootId}/events").UsingGet()).Count).IsEqualTo(2);
        await Assert.That(_server.FindLogEntries(Request.Create().WithPath($"/api/sessions/{rootId}/agents/child/events").UsingGet()).Count).IsEqualTo(1);
    }
}
