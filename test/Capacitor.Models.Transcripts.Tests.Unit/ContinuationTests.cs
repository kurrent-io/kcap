using System.Runtime.CompilerServices;

namespace Capacitor.Models.Transcripts.Tests.Unit;

/// <summary>A context written down between any two lines and read back into a new one projects the rest of the transcript
/// as if nothing had happened.</summary>
public class ContinuationTests {
    static readonly DateTimeOffset Received = new(2026, 9, 4, 10, 0, 0, TimeSpan.Zero);

    // Everything a context can hold, which the fixtures do not all reach: two searches waiting at once and one given out,
    // an exec and two patches ahead of their outputs, and a patch behind its own.
    static readonly string[] CodexWaiting = [
        """{"type":"turn_context","payload":{"model":"gpt-x"}}""",
        """{"type":"event_msg","payload":{"type":"web_search_end","call_id":"ws_a"}}""",
        """{"type":"event_msg","payload":{"type":"web_search_end","call_id":"ws_b"}}""",
        """{"type":"event_msg","payload":{"type":"web_search_end","call_id":"ws_c"}}""",
        """{"type":"response_item","payload":{"type":"web_search_call","status":"completed"}}""",
        """{"type":"event_msg","payload":{"type":"exec_command_end","call_id":"e1","exit_code":3,"stdout":"out","duration":{"secs":1,"nanos":5},"parsed_cmd":[{"type":"read"}]}}""",
        """{"type":"event_msg","payload":{"type":"patch_apply_end","call_id":"p2","success":true,"changes":{"b.cs":{"type":"add","content":"x"}}}}""",
        """{"type":"event_msg","payload":{"type":"patch_apply_end","call_id":"p1","success":false,"changes":{}}}""",
        """{"type":"response_item","payload":{"type":"function_call_output","call_id":"o1","output":"done"}}""",
        """{"type":"response_item","payload":{"type":"web_search_call","status":"completed"}}""",
        """{"type":"event_msg","payload":{"type":"exec_command_end","call_id":"o1","exit_code":0}}""",
        """{"type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":10,"output_tokens":2}}}}""",
        """{"type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":0,"output_tokens":0}}}}""",
        """{"type":"response_item","payload":{"type":"function_call_output","call_id":"e1","output":"a"}}""",
        """{"type":"response_item","payload":{"type":"function_call_output","call_id":"p1","output":"b"}}""",
        """{"type":"response_item","payload":{"type":"function_call_output","call_id":"p2","output":"c"}}""",
        """{"type":"event_msg","payload":{"type":"task_complete","duration_ms":12}}""",
        """{"type":"response_item","payload":{"type":"web_search_call","status":"completed"}}""",
    ];

    // A cancelled prompt and its sibling, a record between a prompt and its answer, and one response in two records.
    static readonly string[] ClaudePrompts = [
        """{"type":"user","uuid":"00000000-0000-0000-0000-0000000000a1","parentUuid":"root","message":{"role":"user","content":"first"}}""",
        """{"type":"user","uuid":"00000000-0000-0000-0000-0000000000a2","parentUuid":"root","message":{"role":"user","content":"second"}}""",
        """{"type":"progress","uuid":"00000000-0000-0000-0000-0000000000a3","parentUuid":"00000000-0000-0000-0000-0000000000A2"}""",
        """{"type":"assistant","uuid":"00000000-0000-0000-0000-0000000000a4","parentUuid":"00000000-0000-0000-0000-0000000000a3","message":{"role":"assistant","content":[{"type":"text","text":"one"}],"usage":{"input_tokens":5,"output_tokens":7}}}""",
        """{"type":"assistant","uuid":"00000000-0000-0000-0000-0000000000a5","parentUuid":"00000000-0000-0000-0000-0000000000a4","message":{"role":"assistant","content":[{"type":"text","text":"two"}],"usage":{"input_tokens":5,"output_tokens":7}}}""",
        """{"type":"user","uuid":"00000000-0000-0000-0000-0000000000a2","parentUuid":"root","message":{"role":"user","content":"second"}}""",
        """{"type":"user","uuid":"00000000-0000-0000-0000-0000000000a6","parentUuid":"00000000-0000-0000-0000-0000000000a5","message":{"role":"user","content":"third"}}""",
    ];

    [Test]
    [Arguments("codex", "Codex/Fixtures/codex-parity")]
    [Arguments("codex", "Codex/Fixtures/codex-subagent")]
    [Arguments("codex", "Codex/Fixtures/codex-code-mode")]
    [Arguments("claude", "Claude/Fixtures/claude-parity")]
    [Arguments("opencode", "OpenCode/Fixtures/v2-tool-turn")]
    [Arguments("opencode", "OpenCode/Fixtures/real-tool-turn")]
    public async Task A_fixture_continues_from_every_line(string vendor, string fixture) =>
        await ContinuesFromEveryLine(vendor, [.. File.ReadLines(Path.Combine(SourceDir(), "Harness", fixture + ".jsonl")).Where(l => l != "#batch")]);

    [Test]
    public async Task Codex_continues_with_everything_waiting() => await ContinuesFromEveryLine("codex", CodexWaiting);

    [Test]
    public async Task Claude_continues_between_prompts() => await ContinuesFromEveryLine("claude", ClaudePrompts);

    /// <summary>The entries are stored and read back by a later build, so a change here needs a new StateVersion.</summary>
    [Test]
    public async Task The_saved_codex_entries_are_fixed() {
        var context = Project("codex", CodexWaiting[..9]).Context;
        var search  = CodexRecord(5);

        await Assert.That(context.StateVersion).IsEqualTo(1);
        await Assert.That(Saved(context)).IsEquivalentTo(new Dictionary<string, string> {
            ["model"]               = "gpt-x",
            ["cluster"]             = $$"""[{"event_id":"{{search:D}}","event_type":"AssistantToolCallsGenerated","tool_name":"web_search"}]""",
            ["searches_waiting"]    = """["ws_b","ws_c"]""",
            ["search:ws_a"]         = "",
            ["search:ws_b"]         = "",
            ["search:ws_c"]         = "",
            [$"search_line:{search:N}"] = "ws_a",
            ["exec:e1"]             = """{"exit_code":3,"duration_ms":1000.000005,"stdout":"out","stderr":null,"parsed_cmd":[{"type":"read"}],"source":null}""",
            ["patch_order"]         = """["p2","p1"]""",
            ["patch:p2"]            = """{"changes":[{"file_path":"b.cs","kind":"add","unified_diff":null,"content":"x","move_path":null}],"success":true}""",
            ["patch:p1"]            = """{"changes":[],"success":false}""",
            ["result:o1"]           = CodexRecord(9).ToString("N"),
        });
        await Assert.That(Saved(Project("codex", CodexWaiting[..12]).Context)).ContainsKey("cluster_finalized");
    }

    /// <inheritdoc cref="The_saved_codex_entries_are_fixed"/>
    [Test]
    public async Task The_saved_claude_entries_are_fixed() {
        var open     = Project("claude", ClaudePrompts[..3]).Context;
        var answered = Project("claude", ClaudePrompts[..4]).Context;

        await Assert.That(open.StateVersion).IsEqualTo(1);
        await Assert.That(Saved(open)).IsEquivalentTo(new Dictionary<string, string> {
            ["open_prompt"]                                          = "000000000000000000000000000000a2",
            ["open_prompt_parent"]                                   = "root",
            ["open_record:00000000-0000-0000-0000-0000000000a2"]     = "",
            ["open_record:00000000-0000-0000-0000-0000000000a3"]     = "",
            ["retracted_by:000000000000000000000000000000a2"]        = "000000000000000000000000000000a1",
        });
        await Assert.That(Saved(answered)).IsEquivalentTo(new Dictionary<string, string> {
            ["usage"]                                         = """{"input_tokens":5,"output_tokens":7}""",
            ["retracted_by:000000000000000000000000000000a2"] = "000000000000000000000000000000a1",
            ["answered:000000000000000000000000000000a2"]     = "",
        });
    }

    [Test]
    [Arguments("codex", "cluster", "not json")]
    [Arguments("codex", "result:x", "not an id")]
    [Arguments("codex", "patch:x", "{}")]
    [Arguments("codex", "patch_order", """["x"]""")]
    [Arguments("codex", "later", "")]
    [Arguments("claude", "usage", "{")]
    [Arguments("claude", "open_prompt_parent", "root")]
    [Arguments("claude", "later", "")]
    [Arguments("opencode", "later", "")]
    public async Task Entries_it_cannot_read_are_refused(string vendor, string key, string value) {
        var context = TranscriptProjection.For(vendor).CreateContext("sess", null);

        await Assert.That(() => context.RestoreState(new Dictionary<string, string> { [key] = value })).Throws<FormatException>();
    }

    static async Task ContinuesFromEveryLine(string vendor, string[] lines) {
        var (whole, _) = Project(vendor, lines);

        for (var at = 0; at <= lines.Length; at++) {
            var (before, saved) = Project(vendor, lines[..at]);
            var restored = TranscriptProjection.For(vendor).CreateContext("sess", null);
            restored.RestoreState(Saved(saved));

            await Assert.That(Saved(restored)).IsEquivalentTo(Saved(saved)).Because($"read back at line {at}");
            var (after, _) = Project(vendor, lines[at..], at, restored);
            await Assert.That(string.Join('\n', [.. before, .. after])).IsEqualTo(string.Join('\n', whole)).Because($"continued at line {at}");
        }
    }

    static (List<string> Output, TranscriptContext Context) Project(string vendor, string[] lines, int from = 0, TranscriptContext? context = null) {
        var projection = TranscriptProjection.For(vendor);
        context ??= projection.CreateContext("sess", null);

        List<string> output = [];
        for (var i = 0; i < lines.Length; i++) {
            var result = projection.Project(lines[i], from + i + 1, Received, context);
            output.Add($"{from + i + 1} {result.Rejected}");
            output.AddRange(result.Events.Select(Render));
            output.AddRange(result.Amendments.Select(a => $"{a.TargetEventId} {a.Slug} {a.Extension}"));
        }

        return (output, context);
    }

    static string Render(CanonicalEvent e) {
        var payload = e.Payload is UsageApplied u
            ? $"{u.Usage} {u.AnchorEventId} {u.CacheCreationTokens} {string.Join(',', u.Targets)}"
            : CanonicalEventJson.Write(e.Payload);

        return $"{e.EventType} {e.EventId} {e.Timestamp:O} {e.RecordTimestamp} {e.CausedBy} {e.Usage} {e.UsageIsEcho} {e.CacheCreationTokens} {payload}";
    }

    static Dictionary<string, string> Saved(TranscriptContext context) {
        var state = new Dictionary<string, string>();
        context.SaveState(state);

        return state;
    }

    static Guid CodexRecord(int line) =>
        TranscriptProjection.For("codex").Project(CodexWaiting[line - 1], line, Received, TranscriptProjection.For("codex").CreateContext("sess", null)).Events[0].EventId;

    static string SourceDir([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
