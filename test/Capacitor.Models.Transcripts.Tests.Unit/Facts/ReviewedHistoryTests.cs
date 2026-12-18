using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Harness.Codex;

namespace Capacitor.Models.Transcripts.Tests.Unit.Facts;

/// The reviewed histories published with the schema: which facts each client's own captured records stand for. Every
/// capture runs through the real projection from its first line, restarted after each, and the lines a history names must
/// give exactly the events it lists. Event ids in a history that are not ids but labels, which the schema's authors gave
/// the events kcap derives an id for, are matched by position.
public class ReviewedHistoryTests {
    public static IEnumerable<Func<(string History, string Feed, bool ChecksUsage)>> Histories() => [
        () => ("claude-equal-counters", "claude", true),
        () => ("codex-search-resume", "codex", true),
        () => ("codex-late-patch", "codex", true),
        () => ("codex-code-mode", "codex", true),
        () => ("codex-hosted-items", "codex-hosted", true),
        () => ("kiro-unmatched-results", "kiro", true),
        () => ("opencode-write-read", "opencode", true),
        // It is about the failed read, and leaves out the charge its message has too.
        () => ("opencode-missing-file", "opencode", false),
        () => ("antigravity-resumed-trajectory", "antigravity-hosted", true),
    ];

    [Test]
    [MethodDataSource(nameof(Histories))]
    public async Task A_capture_projects_to_its_reviewed_history(string history, string feed, bool checksUsage) {
        var inputs  = JsonNode.Parse(FactSource.Document($"test/Capacitor.Models.Transcripts.Tests.Unit/Facts/Histories/{history}.json"))!["inputs"]!.AsArray();
        var sources = new Dictionary<string, FactSource>();
        var lines   = new Dictionary<string, IReadOnlyList<ProjectionResult>>();
        var labels  = new Dictionary<string, string>();

        foreach (var input in inputs) {
            var path = input!["path"]!.GetValue<string>();
            if (!lines.TryGetValue(path, out var projected))
                lines[path] = projected = input["line"] is null
                    ? [Source(feed, "").Project(Compact(FactSource.Document(path)))]
                    : [.. FactSource.Fixture(path).Select(l => Source(feed, l).Project(l))];

            var number = input["line"]?.GetValue<int>() ?? 1;
            if (input["record"] is { } record)
                await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(FactSource.Fixture(path)[number - 1]), record)).IsTrue().Because($"{history}: line {number} of {path} is not the record that was reviewed");

            var actual   = projected[number - 1].Events.Where(e => checksUsage || e.EventType != CanonicalEventTypes.UsageApplied).ToList();
            var expected = input["events"]!.AsArray();
            await Assert.That(string.Join(", ", actual.Select(e => e.EventType))).IsEqualTo(string.Join(", ", expected.Select(e => e!["type"]!.GetValue<string>()))).Because($"{history}: line {number}");

            foreach (var (e, a) in expected.Zip(actual)) await Compare(e!, a, labels, $"{history}: line {number}");
        }

        FactSource Source(string name, string line) {
            var key = name == "codex-hosted" ? CodexHostedFacts.ThreadOf(line) ?? "" : "";
            if (!sources.TryGetValue(key, out var source)) sources[key] = source = new(Projection(name));
            return source;
        }
    }

    static IFactProjection Projection(string feed) =>
        (feed.EndsWith("-hosted", StringComparison.Ordinal) ? FactProjection.ForHosted(feed[..^"-hosted".Length]) : FactProjection.For(feed))!;

    static async Task Compare(JsonNode expected, CanonicalEvent actual, Dictionary<string, string> labels, string where) {
        var id = expected["id"]!.GetValue<string>();
        if (Guid.TryParse(id, out _)) await Assert.That(actual.EventId.ToString()).IsEqualTo(id).Because(where);
        else labels[id] = actual.EventId.ToString();

        var payload = expected["payload"]!.ToJsonString();
        foreach (var field in (string[])["anchor_event_id", "target_event_id", "event_id"])
            foreach (var (label, eventId) in labels) payload = payload.Replace($"\"{field}\":\"{label}\"", $"\"{field}\":\"{eventId}\"", StringComparison.Ordinal);

        var written = JsonNode.Parse(CanonicalEventJson.Write(actual.Payload))!.AsObject();
        if (expected["payload"]!["timestamp"] is null) written.Remove("timestamp");

        // Through the same reader and writer, so that a count written as a string and one written as a number are equal.
        var reviewed = CanonicalEventJson.Write(CanonicalEventJson.TryParse(actual.EventType, payload) ?? throw new JsonException($"{where}: the reviewed payload does not read"));
        await Assert.That(Pretty(written)).IsEqualTo(Pretty(JsonNode.Parse(reviewed)!)).Because(where);
    }

    static string Compact(string document) => JsonNode.Parse(document)!.ToJsonString();

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    static string Pretty(JsonNode node) => node.ToJsonString(Indented);
}
