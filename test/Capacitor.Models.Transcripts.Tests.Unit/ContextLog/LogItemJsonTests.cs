using System.Text.Json;
using Capacitor.Models.Transcripts.ContextLog;

namespace Capacitor.Models.Transcripts.Tests.Unit.ContextLog;

public class LogItemJsonTests {
    static readonly DateTimeOffset At = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Each_kind_round_trips_through_its_discriminator() {
        LogItem item = new LogToolInteraction {
            Position = 9_007_199_254_740_993UL, Stream = "AgentSession-a", EventNumber = 4,
            At = At, Author = new("agent", "p1", "Codex", "codex", "gpt-5"), CallId = "c1", ToolName = "shell",
            ToolKind = "execute", Result = "ok", ChangedPaths = ["a.cs"]
        };
        var json = JsonSerializer.Serialize(item, LogItemJsonContext.Default.LogItem);
        await Assert.That(json).StartsWith("{\"kind\":\"tool_interaction\"");
        var read = (LogToolInteraction)JsonSerializer.Deserialize(json, LogItemJsonContext.Default.LogItem)!;
        // record equality compares ChangedPaths (string[]) by reference: compare the re-serialized JSON and the array by content
        await Assert.That(JsonSerializer.Serialize<LogItem>(read, LogItemJsonContext.Default.LogItem)).IsEqualTo(json);
        await Assert.That(read.ChangedPaths).IsEquivalentTo(["a.cs"]);
        await Assert.That(read.Position).IsEqualTo(9_007_199_254_740_993UL);
    }

    [Test]
    public async Task An_unknown_kind_reads_as_a_plain_item() {
        var read = JsonSerializer.Deserialize("""{"kind":"future_thing","position":1,"stream":"s","event_number":0,"at":"2026-11-30T00:00:00+00:00","author":{"kind":"system","id":"x","display":"x"}}""", LogItemJsonContext.Default.LogItem);
        await Assert.That(read!.GetType()).IsEqualTo(typeof(LogItem));
    }

    [Test]
    public async Task A_kind_after_other_properties_still_selects_the_type() {
        var read = JsonSerializer.Deserialize("""{"position":1,"stream":"s","event_number":0,"at":"2026-11-30T00:00:00+00:00","author":{"kind":"user","id":"u","display":"U"},"kind":"user_message","text":"hi"}""", LogItemJsonContext.Default.LogItem);
        await Assert.That(read).IsTypeOf<LogUserMessage>();
    }
}
