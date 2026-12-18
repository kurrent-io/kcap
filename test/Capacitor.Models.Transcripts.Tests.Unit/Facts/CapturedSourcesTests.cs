using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Harness.Codex;
using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;
using TUnit.Assertions.Enums;

namespace Capacitor.Models.Transcripts.Tests.Unit.Facts;

/// What holds for every client's own records, whatever is in them.
public class CapturedSourcesTests {
    const string Transcripts = "test/Capacitor.Models.Transcripts.Tests.Unit/Harness";
    const string Hosted      = "test/Capacitor.Cli.Daemon.Tests.Unit/Harness";

    public static IEnumerable<Func<(string Vendor, bool IsHosted, string Path)>> Captures() => [
        () => ("claude", false, $"{Transcripts}/Claude/Fixtures/claude-parity.jsonl"),
        () => ("codex", false, $"{Transcripts}/Codex/Fixtures/codex-parity.jsonl"),
        () => ("codex", false, $"{Transcripts}/Codex/Fixtures/codex-subagent.jsonl"),
        () => ("codex", false, $"{Transcripts}/Codex/Fixtures/codex-code-mode.jsonl"),
        () => ("codex", false, $"{Transcripts}/Codex/Fixtures/codex-skill-injection.jsonl"),
        () => ("kiro", false, $"{Transcripts}/Kiro/Fixtures/kiro-session.jsonl"),
        () => ("kiro", false, $"{Transcripts}/Kiro/Fixtures/kiro-turns.jsonl"),
        () => ("opencode", false, $"{Transcripts}/OpenCode/Fixtures/real-tool-turn.jsonl"),
        () => ("opencode", false, $"{Transcripts}/OpenCode/Fixtures/subagent-parent.jsonl"),
        () => ("opencode", false, $"{Transcripts}/OpenCode/Fixtures/subagent-child.jsonl"),
        () => ("opencode", false, $"{Transcripts}/OpenCode/Fixtures/tool-turn.jsonl"),
        () => ("opencode", false, $"{Transcripts}/OpenCode/Fixtures/text-turn.jsonl"),
        () => ("opencode", false, $"{Transcripts}/OpenCode/Fixtures/v2-tool-turn.jsonl"),
        () => ("opencode", false, $"{Transcripts}/OpenCode/Fixtures/v2-shell-and-error.jsonl"),
        () => ("opencode", false, $"{Transcripts}/OpenCode/Fixtures/v2-subagent-parent.jsonl"),
        () => ("opencode", false, $"{Transcripts}/OpenCode/Fixtures/v2-subagent-child.jsonl"),
        () => ("antigravity", false, $"{Transcripts}/Antigravity/Fixtures/antigravity-turns.jsonl"),
        () => ("antigravity", false, $"{Transcripts}/Antigravity/Fixtures/antigravity-text-and-tool-turn.jsonl"),
        () => ("antigravity", false, $"{Transcripts}/Antigravity/Fixtures/antigravity-failing-tool-turn.jsonl"),
        () => ("antigravity", false, $"{Transcripts}/Antigravity/Fixtures/antigravity-generic-results-cli-calls.jsonl"),
        () => ("antigravity", false, $"{Transcripts}/Antigravity/Fixtures/antigravity-generic-results-cli-failures.jsonl"),
        () => ("antigravity", false, $"{Transcripts}/Antigravity/Fixtures/antigravity-generic-results-desktop.jsonl"),
        () => ("codex", true, $"{Hosted}/Codex/Fixtures/codex-hosted-items.jsonl"),
        () => ("antigravity", true, $"{Hosted}/Antigravity/Engine/Fixtures/resume-snapshot.jsonl"),
        () => ("antigravity", true, $"{Hosted}/Antigravity/Engine/Fixtures/stream-background-result.jsonl"),
        () => ("antigravity", true, $"{Hosted}/Antigravity/Engine/Fixtures/stream-hosted.jsonl"),
        () => ("antigravity", true, $"{Hosted}/Antigravity/Engine/Fixtures/stream-review.jsonl"),
    ];

    [Test]
    [MethodDataSource(nameof(Captures))]
    public async Task A_recorder_that_restarts_after_every_line_records_the_same_facts(string vendor, bool isHosted, string path) {
        foreach (var lines in Sources(vendor, isHosted, path)) {
            var whole     = Run(vendor, isHosted, lines, restarts: false);
            var restarted = Run(vendor, isHosted, lines, restarts: true);

            await Assert.That(whole).IsNotEmpty();
            await Assert.That(restarted.Select(Written)).IsEquivalentTo(whole.Select(Written), CollectionOrdering.Matching);
        }
    }

    [Test]
    [MethodDataSource(nameof(Captures))]
    public async Task Every_fact_is_one_a_strict_receiver_accepts(string vendor, bool isHosted, string path) {
        foreach (var lines in Sources(vendor, isHosted, path)) {
            var facts = Run(vendor, isHosted, lines, restarts: false);

            foreach (var fact in facts) {
                await Assert.That(ToolFactCheck.Fault(fact.Payload, fact.EventId)).IsNull().Because(Written(fact));
                await Assert.That(fact.Usage is null && !fact.UsageIsEcho && fact.CacheCreationTokens is null).IsTrue().Because("a charge is a fact of its own");

                var back = CanonicalEventJson.TryParse(fact.EventType, CanonicalEventJson.Write(fact.Payload))!;
                await Assert.That(CanonicalEventJson.Write(back)).IsEqualTo(CanonicalEventJson.Write(fact.Payload));
                await Assert.That(ToolFactCheck.Fault(back, fact.EventId)).IsNull();
            }

            var changed = facts.GroupBy(f => f.EventId).Where(g => g.Select(Written).Distinct().Count() > 1).Select(g => Written(g.First()));
            await Assert.That(changed).IsEmpty().Because("an id names one fact for good");
        }
    }

    [Test]
    [MethodDataSource(nameof(Captures))]
    public async Task Replaying_a_source_reaches_no_contradiction_however_often_it_is_delivered(string vendor, bool isHosted, string path) {
        foreach (var lines in Sources(vendor, isHosted, path)) {
            var facts = Run(vendor, isHosted, lines, restarts: false);
            var once  = RecordedEvents.Read([.. facts]);
            var twice = RecordedEvents.Read([.. facts, .. facts]);

            await Assert.That(once.Rejected).IsEmpty();
            await Assert.That(once.Unresolved).IsEmpty();
            await Assert.That(twice.Uses.Select(u => (u.Key, u.State, u.Result?.Outcome))).IsEquivalentTo(once.Uses.Select(u => (u.Key, u.State, u.Result?.Outcome)), CollectionOrdering.Matching);
            await Assert.That(twice.Charges.Select(c => (c.Id, c.Usage.TotalTokens))).IsEquivalentTo(once.Charges.Select(c => (c.Id, c.Usage.TotalTokens)), CollectionOrdering.Matching);
            // A call or a result is in exactly one row.
            await Assert.That(once.Uses.Count(u => u.Call is not null)).IsEqualTo(facts.DistinctBy(f => f.EventId).Sum(f => (f.Payload as AssistantToolCallsGenerated)?.ToolCalls.Count ?? 0));
            await Assert.That(once.Uses.Count(u => u.Result is not null)).IsEqualTo(facts.DistinctBy(f => f.EventId).Count(f => f.Payload is ToolResultReceived));
        }
    }

    /// The server dedups by these ids, so a session recorded one way must not be recorded again the other way under new ones.
    [Test]
    [MethodDataSource(nameof(Captures))]
    public async Task The_events_the_recording_projection_returns_keep_their_ids(string vendor, bool isHosted, string path) {
        if (isHosted) return;

        var projection = TranscriptProjection.For(vendor)!;
        var context    = projection.CreateContext("sess", null);
        var lines      = Sources(vendor, isHosted, path).Single();
        var recorded   = lines.Where(l => l != "#batch").SelectMany((l, i) => projection.Project(l, i + 1, FactSource.Received, context).Events).Where(IsMessage);
        var facts      = Run(vendor, isHosted, lines, restarts: false).Where(IsMessage).ToList();

        var missing = recorded.Where(r => facts.All(f => (f.EventId, f.EventType) != (r.EventId, r.EventType))).Select(Written);
        // A background command's running reply is a progress report there, not a result.
        await Assert.That(missing.Where(m => vendor != "antigravity" || !m.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))).IsEmpty();
    }

    static bool IsMessage(CanonicalEvent evt) =>
        evt.Payload is UserMessageReceived or AssistantTextGenerated or AssistantThinkingGenerated or AssistantToolCallsGenerated or ToolResultReceived;

    static List<CanonicalEvent> Run(string vendor, bool isHosted, IReadOnlyList<string> lines, bool restarts) =>
        new FactSource(isHosted ? FactProjection.ForHosted(vendor)! : FactProjection.For(vendor)!, restarts: restarts).All(lines);

    /// Codex's threads share one connection, and each is a source of its own.
    static IEnumerable<IReadOnlyList<string>> Sources(string vendor, bool isHosted, string path) {
        var lines = FactSource.Fixture(path);
        return vendor == "codex" && isHosted ? lines.GroupBy(l => CodexHostedFacts.ThreadOf(l) ?? "").Select(g => g.ToList()) : [lines];
    }

    static string Written(CanonicalEvent evt) => $"{evt.EventType} {evt.EventId} {evt.Timestamp:O} {CanonicalEventJson.Write(evt.Payload)}";
}
