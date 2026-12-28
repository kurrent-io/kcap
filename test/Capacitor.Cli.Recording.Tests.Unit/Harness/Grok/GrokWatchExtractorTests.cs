using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Grok;
using Capacitor.Cli.Recording.Harness.Grok;

namespace Capacitor.Cli.Recording.Tests.Unit.Harness.Grok;

/// <summary>
/// The watcher reads Grok's <c>updates.jsonl</c> (ACP <c>session/update</c> lines) for its title and
/// event counts, rather than falling through to Claude's <c>type:"user"|"assistant"</c> shape.
/// </summary>
public class GrokWatchExtractorTests {
    static string Update(string kind, string text, string method = "session/update") => new JsonObject {
        ["timestamp"] = 1,
        ["method"]    = method,
        ["params"]    = new JsonObject {
            ["sessionId"] = "s",
            ["update"]    = new JsonObject {
                ["sessionUpdate"] = kind,
                ["content"]       = new JsonObject { ["type"] = "text", ["text"] = text },
            },
            ["_meta"] = new JsonObject { ["eventId"] = "s-1" },
        },
    }.ToJsonString();

    const string ToolCall =
        """{"timestamp":1,"method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"tool_call","toolCallId":"c1","title":"list_dir","rawInput":{}},"_meta":{"eventId":"s-2"}}}""";

    [Test]
    public async Task The_user_s_prompt_is_title_text() {
        await Assert.That(TranscriptLineText.TryExtractUserText(Update("user_message_chunk", "summarize the repo"), "grok"))
            .IsEqualTo("summarize the repo");
        await Assert.That(TranscriptLineText.TryExtractUserText(Update("agent_message_chunk", "here it is"), "grok")).IsNull();
    }

    [Test]
    public async Task The_agent_s_message_is_assistant_text_but_its_thinking_is_not() {
        await Assert.That(TranscriptLineText.TryExtractAssistantText(Update("agent_message_chunk", "here it is"), "grok")).IsEqualTo("here it is");
        await Assert.That(TranscriptLineText.TryExtractAssistantText(Update("agent_thought_chunk", "hmm"), "grok")).IsNull();
    }

    [Test]
    public async Task Only_conversational_lines_count_as_events() {
        await Assert.That(TranscriptLineText.IsEvent(Update("user_message_chunk", "go"), "grok")).IsTrue();
        await Assert.That(TranscriptLineText.IsEvent(Update("agent_message_chunk", "ok"), "grok")).IsTrue();
        await Assert.That(TranscriptLineText.IsEvent(ToolCall, "grok")).IsFalse();
        await Assert.That(TranscriptLineText.IsEvent(Update("agent_message_chunk", "ok", "_x.ai/session/update"), "grok")).IsFalse();
    }

    [Test]
    public async Task Unified_rows_keep_their_positions_when_the_watcher_restarts() {
        using var tmp = new TempDir();
        var id = Guid.NewGuid();
        var paths = new GrokPaths(new UserHome(tmp.Path), tmp.Path);
        const string prompt = """{"role":"user","message":{"content":[{"type":"text","text":"<user_query>\nask\n</user_query>"}]}}""";
        const string reply = """{"role":"assistant","message":{"content":[{"type":"text","text":"answer"}]}}""";
        var input = tmp.CreateFile(["agent-host", "projects", "workspace", "agent-transcripts", $"{id:D}", $"{id:D}.jsonl"], prompt + "\n" + reply + "\n");
        var output = tmp.PathTo("copy.jsonl");

        new GrokLiveTranscript().Refresh(paths, id, output);
        var first = File.ReadAllLines(output);
        File.AppendAllText(input, prompt + "\n" + reply + "\n");
        new GrokLiveTranscript().Refresh(paths, id, output);
        var rows = File.ReadAllLines(output);

        await Assert.That(rows.Length).IsEqualTo(4);
        await Assert.That(rows.Take(2).SequenceEqual(first)).IsTrue();
        await Assert.That(rows[0]).IsNotEqualTo(rows[2]);
        await Assert.That(TranscriptLineText.TryExtractUserText(rows[2], "grok")).IsEqualTo("ask");
        await Assert.That(TranscriptLineText.TryExtractAssistantText(rows[3], "grok")).IsEqualTo("answer");
    }

    [Test]
    public async Task The_unified_final_drain_waits_on_the_native_file_and_refreshes_the_copy() {
        using var tmp = new TempDir();
        var id = Guid.NewGuid();
        var paths = new GrokPaths(new UserHome(tmp.Path), tmp.Path);
        const string reply = """{"role":"assistant","message":{"content":[{"type":"text","text":"last reply"}]}}""";
        var input = tmp.CreateFile(["agent-host", "projects", "workspace", "agent-transcripts", $"{id:D}", $"{id:D}.jsonl"], reply[..^1]);
        var output = tmp.PathTo("copy.jsonl");
        var live = new GrokLiveTranscript();

        live.Refresh(paths, id, output);
        var finishing = live.RefreshFinalAsync(paths, id, output, TimeProvider.System, CancellationToken.None);
        await Assert.That(finishing.IsCompleted).IsFalse();
        File.AppendAllText(input, "}\n");

        await Assert.That(await finishing).IsTrue();
        await Assert.That(TranscriptLineText.TryExtractAssistantText(File.ReadAllLines(output).Single(), "grok"))
            .IsEqualTo("last reply");
    }
}
