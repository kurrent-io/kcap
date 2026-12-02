using Capacitor.Models.Transcripts.Harness.Codex;

namespace Capacitor.Models.Transcripts.Tests.Unit.Harness.Codex;

/// <summary>What the server's raw Codex route reads beside a line's events, read on the client for the canonical route:
/// the record's type and timestamp, for a root and a subagent's rollout alike, and never a title or a turn end.</summary>
public class CodexLineSignalsTests {
    static LineSignals Read(string line, string? agentId = null) => CodexLineSignals.Instance.Read(line, "sess", agentId);

    [Test]
    [Arguments(null)]
    [Arguments("019a0000-0000-7000-8000-000000000002")]
    public async Task A_line_carries_its_record_type_and_timestamp_as_written(string? agentId) =>
        await Assert.That(Read("""{"timestamp":"2026-11-16T08:00:01.123Z","type":"event_msg","payload":{"type":"task_complete"}}""", agentId))
            .IsEqualTo(new LineSignals(null, null, "event_msg", "2026-11-16T08:00:01.123Z", null, false));

    /// <summary>The server reads a timestamp only when it is a string, and the line's events then fall back to line order.</summary>
    [Test]
    public async Task A_timestamp_that_is_not_a_string_is_none() =>
        await Assert.That(Read("""{"timestamp":1795148348,"type":"response_item","payload":{}}"""))
            .IsEqualTo(new LineSignals(null, null, "response_item", null, null, false));

    [Test]
    public async Task Codex_reads_with_this_reader() =>
        await Assert.That(TranscriptSignals.For("codex")).IsSameReferenceAs(CodexLineSignals.Instance);

    [Test]
    [Arguments("")]
    [Arguments("garbage")]
    [Arguments("[1]")]
    public async Task A_line_that_is_not_a_json_object_carries_nothing(string line) =>
        await Assert.That(Read(line)).IsEqualTo(LineSignals.None);
}
