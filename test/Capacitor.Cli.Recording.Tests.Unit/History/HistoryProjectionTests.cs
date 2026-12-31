using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Transcripts;
using Capacitor.Cli.Recording.History;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Recording.Tests.Unit.History;

public class HistoryProjectionTests {
    const string Session = "a1b2c3d4e5f60718293a4b5c6d7e8f90";
    const string Lost    = """{"type":"kcap_capture_loss","reason":"input_limit","input_utf16_length":9,"input_utf8_bytes":9}""";

    static readonly DateTimeOffset   Received = new(2026, 9, 4, 10, 0, 0, TimeSpan.Zero);
    static readonly SourceCheckpoint Start    = new(Guid.Empty, 1, 0, -1, SourceCursor.Start, 0, new Dictionary<string, string>(), new());

    /// <summary>A store that already holds these events meets them again when a source is read again, so an id that came out
    /// differently would record them twice.</summary>
    [Test]
    public async Task The_ids_of_what_history_adds_are_fixed() {
        var codex = Project("codex",
            """{"type":"response_item","payload":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"one"}]}}""",
            """{"type":"response_item","payload":{"type":"function_call_output","call_id":"c1","output":"out"}}""",
            """{"type":"event_msg","payload":{"type":"exec_command_end","call_id":"c1","exit_code":0,"stdout":"out"}}""",
            """{"type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":10,"output_tokens":2}}}}""",
            """{"type":"event_msg","payload":{"type":"task_complete","duration_ms":12}}""",
            Lost);

        var claude = Project("claude",
            $$"""{"type":"ai-title","sessionId":"{{Session}}","aiTitle":"A title"}""",
            """{"type":"system","subtype":"turn_duration","uuid":"00000000-0000-0000-0000-0000000000a5","durationMs":12}""");

        string[] ids = [.. codex.Concat(claude).Where(e => e.Type.StartsWith("Local", StringComparison.Ordinal) || e.Type is "ToolResultAmended" or "UsageApplied")
            .Select(e => $"{e.Type} {e.Line} {e.EventId:D}")];

        await Assert.That(ids).IsEquivalentTo([
            "ToolResultAmended 2 44246480-9c05-e450-f4be-a3debbf4f0be",
            "UsageApplied 3 74460dab-eec0-50c1-4d33-2f4d648a41cc",
            "LocalEventAmended 4 ff9883b8-b096-fb8b-8afa-9b15460e813d",
            "LocalCaptureLost 5 64c37aa4-de93-b96f-696d-c52773a3d38e",
            "LocalTitleSeen 0 be11643f-288d-1c88-3eed-53ed6fe55d1b",
            "LocalTurnEnded 1 aefa7c5b-cbdc-4890-2bce-91b42a4a3f97",
        ], CollectionOrdering.Matching);
    }

    /// <summary>The loss is recorded in the line's place, and the one who places rows is asked about it, because the line was
    /// there.</summary>
    [Test]
    public async Task A_lost_line_leaves_its_marker() {
        var asked  = 0;
        var events = Projection("codex").Project(Lost, 7, Received, () => { asked++; return null; });

        await Assert.That(events.Single()).Member(e => e.Type, type => type.IsEqualTo("LocalCaptureLost")).And.Member(e => e.Line, line => line.IsEqualTo(7));
        await Assert.That(asked).IsEqualTo(1);
    }

    /// <summary>A transcript can hold a line of the marker's shape, and no projection has read it.</summary>
    [Test]
    public async Task A_marker_keeps_only_what_a_marker_says() {
        const string written = """{"type":"kcap_capture_loss","version":1,"reason":"regex_timeout","input_utf16_length":9,"input_utf8_bytes":"text","extra":"text"}""";

        var kept = Projection("codex").Project(written, 7, Received, () => null).Single().Payload.GetProperty("marker").GetRawText();
        var said = Projection("codex").Project(written.Replace("regex_timeout", "text"), 7, Received, () => null).Single().Payload.GetRawText();

        await Assert.That(kept).IsEqualTo("""{"type":"kcap_capture_loss","version":1,"reason":"regex_timeout","input_utf16_length":9}""");
        await Assert.That(said).DoesNotContain("text");
    }

    [Test]
    public async Task Only_a_state_of_this_version_is_restored() {
        var later = Start with { StateVersion = 99, Cursor = new(1, 10) };

        await Assert.That(HistoryProjection.Restore(Source("codex"), later)).IsNull();
        await Assert.That(HistoryProjection.Restore(Source("codex"), later with { StateVersion = Projection("codex").StateVersion })).IsNotNull();
        await Assert.That(HistoryProjection.Restore(Source("codex"), Start)).IsNotNull();
    }

    static List<CanonicalBatchEvent> Project(string vendor, params string[] lines) {
        var projection = Projection(vendor);

        return [.. lines.SelectMany((line, i) => projection.Project(line, i, Received, () => null))];
    }

    static HistoryProjection Projection(string vendor) => new(Source(vendor));

    static HistorySource Source(string vendor) => new(vendor, Session, null);
}
