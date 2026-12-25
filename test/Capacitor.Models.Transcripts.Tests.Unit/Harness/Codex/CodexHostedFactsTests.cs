using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Tests.Unit.Facts;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tests.Unit.Harness.Codex;

public class CodexHostedFactsTests {
    static string Item(bool ended, string id, long at) {
        var (method, time, status, result) = ended
            ? ("item/completed", "completedAtMs", "completed", ""","result":{"content":[{"type":"text","text":"done"}]}""")
            : ("item/started", "startedAtMs", "inProgress", "");
        return $$"""{"method":"{{method}}","params":{"threadId":"t","turnId":"u","{{time}}":{{at}},"item":{"type":"mcpToolCall","id":"{{id}}","server":"s","tool":"run","arguments":{},"status":"{{status}}"{{result}}""" + "}}}";
    }

    /// A server refuses a batch with two copies of an event that differ, and a call given again at its end would have the
    /// end's time.
    [Test]
    public async Task An_item_that_ends_after_many_others_gives_its_call_once() {
        string[] lines = [
            Item(false, "c1", 1_000),
            .. Enumerable.Range(0, 600).SelectMany(i => (string[])[Item(false, $"o{i}", 2_000 + i), Item(true, $"o{i}", 3_000 + i)]),
            Item(true, "c1", 9_000),
        ];
        var facts = new FactSource(FactProjection.ForHosted("codex")!).All(lines);

        await Assert.That(facts.GroupBy(e => e.EventId).Where(g => g.Count() > 1).Select(g => g.Key)).IsEmpty();
        await Assert.That(facts.Count(e => e.Payload is ToolResultReceived)).IsEqualTo(601);
    }
}
