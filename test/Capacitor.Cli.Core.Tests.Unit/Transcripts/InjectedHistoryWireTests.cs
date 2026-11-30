using System.Text.Json;
using Capacitor.Cli.Core.Transcripts;
using Capacitor.Remote.Models;

namespace Capacitor.Cli.Core.Tests.Unit.Transcripts;

/// <summary>Pins the daemon and desktop mirrors of the injected-history mark against the server's literals.</summary>
public class InjectedHistoryWireTests {
    const string Grant = "0123456789abcdef0123456789abcdef";

    const string MarkedEvent =
        $$"""{"type":"UserMessageReceived","payload":{"a":1},"event_id":"11111111-1111-1111-1111-111111111111","line":3,"timestamp":"1970-01-01T00:00:00+00:00","injected_history":"{{Grant}}"}""";

    [Test]
    public async Task A_marked_batch_event_reads_its_grant() {
        var read = JsonSerializer.Deserialize(MarkedEvent, CapacitorJsonContext.Default.CanonicalBatchEvent)!;

        await Assert.That(read.InjectedHistory).IsEqualTo(Grant);
    }

    [Test]
    public async Task A_marked_envelope_reads_its_grant() {
        var read = JsonSerializer.Deserialize(
            $$"""{"contract_version":1,"seq":4,"kind":"user_message","injected_history":"{{Grant}}"}""",
            CapacitorJsonContext.Default.AcpEventEnvelope)!;

        await Assert.That(read.InjectedHistory).IsEqualTo(Grant);
    }

    [Test]
    public async Task An_unmarked_event_and_envelope_serialize_without_the_field() {
        var batchEvent = new CanonicalBatchEvent {
            Type = "UserMessageReceived", Payload = JsonElement.Parse("""{"a":1}"""),
            EventId = Guid.Empty, Line = 3, Timestamp = DateTimeOffset.UnixEpoch
        };

        await Assert.That(JsonSerializer.Serialize(batchEvent, CapacitorJsonContext.Default.CanonicalBatchEvent)).DoesNotContain("injected_history");
        await Assert.That(JsonSerializer.Serialize(new AcpEventEnvelope(Kind: AcpEventKind.UserMessage), CapacitorJsonContext.Default.AcpEventEnvelope)).DoesNotContain("injected_history");
    }

    [Test]
    public async Task A_marked_event_and_envelope_serialize_the_grant_under_its_wire_name() {
        var batchEvent = JsonSerializer.Deserialize(MarkedEvent, CapacitorJsonContext.Default.CanonicalBatchEvent)!;

        await Assert.That(JsonSerializer.Serialize(batchEvent, CapacitorJsonContext.Default.CanonicalBatchEvent)).Contains($"\"injected_history\":\"{Grant}\"");
        await Assert.That(JsonSerializer.Serialize(new AcpEventEnvelope(Kind: AcpEventKind.UserMessage, InjectedHistory: Grant), CapacitorJsonContext.Default.AcpEventEnvelope))
            .Contains($"\"injected_history\":\"{Grant}\"");
    }

    [Test]
    public async Task The_desktop_dto_reads_the_flag_and_defaults_false() {
        var marked   = JsonSerializer.Deserialize("""{"event_type":"x","is_injected_history":true}""", RemoteModelsJsonContext.Default.SessionEventDto)!;
        var unmarked = JsonSerializer.Deserialize("""{"event_type":"x"}""", RemoteModelsJsonContext.Default.SessionEventDto)!;

        await Assert.That(marked.IsInjectedHistory).IsTrue();
        await Assert.That(unmarked.IsInjectedHistory).IsFalse();
    }
}
