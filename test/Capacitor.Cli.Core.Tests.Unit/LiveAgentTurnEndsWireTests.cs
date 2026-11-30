using System.Text.Json;

namespace Capacitor.Cli.Core.Tests.Unit;

/// <summary>The daemon's live-agent report carries a turn-end count the server reads: a payload without it reads
/// null, one with it reads the count, and a null count stays out of the bytes an older server receives.</summary>
public class LiveAgentTurnEndsWireTests {
    [Test]
    public async Task A_payload_without_turn_ends_reads_null() {
        var info = JsonSerializer.Deserialize(
            """{"id":"a1","kind":"Interactive","created_at":"2026-11-30T00:00:00+00:00"}""", CapacitorJsonContext.Default.LiveAgentInfo);

        await Assert.That(info.TurnEnds).IsNull();
    }

    [Test]
    public async Task A_payload_with_turn_ends_reads_the_count() {
        var info = JsonSerializer.Deserialize(
            """{"id":"a1","kind":"Interactive","created_at":"2026-11-30T00:00:00+00:00","turn_ends":3}""", CapacitorJsonContext.Default.LiveAgentInfo);

        await Assert.That(info.TurnEnds).IsEqualTo(3UL);
    }

    [Test]
    public async Task A_null_count_is_omitted_and_a_set_one_is_written() {
        var created = new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);

        var without = JsonSerializer.Serialize(new LiveAgentInfo("a1", "Interactive", created), CapacitorJsonContext.Default.LiveAgentInfo);
        var with = JsonSerializer.Serialize(new LiveAgentInfo("a1", "Interactive", created, TurnEnds: 3), CapacitorJsonContext.Default.LiveAgentInfo);

        await Assert.That(without).DoesNotContain("turn_ends");
        await Assert.That(with).Contains("\"turn_ends\":3");
    }
}
