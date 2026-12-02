using System.Text.Json;

namespace Capacitor.Cli.Core.Tests.Unit;

/// <summary>Pins the <c>StopAgentKeepingSession</c> argument the server sends, and that a field a later server adds is ignored.</summary>
public class StopAgentKeepingSessionWireTests {
    const string Literal = """{"agent_id":"a1"}""";

    [Test]
    public async Task The_command_reads_and_round_trips() {
        var value = JsonSerializer.Deserialize(Literal, CapacitorJsonContext.Default.StopAgentKeepingSessionCommand);

        await Assert.That(value.AgentId).IsEqualTo("a1");
        await Assert.That(JsonSerializer.Serialize(value, CapacitorJsonContext.Default.StopAgentKeepingSessionCommand)).IsEqualTo(Literal);
    }

    [Test]
    public async Task A_field_this_daemon_does_not_know_is_ignored() {
        var value = JsonSerializer.Deserialize("""{"agent_id":"a1","reason":"posture"}""", CapacitorJsonContext.Default.StopAgentKeepingSessionCommand);

        await Assert.That(value.AgentId).IsEqualTo("a1");
    }
}
