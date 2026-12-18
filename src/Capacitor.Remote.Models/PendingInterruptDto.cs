using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

/// One open interrupt; `event` is its `InterruptIssued` exactly as the events route serves it. `answerable` says whether
/// an ACP agent or a hook waits on the server now to answer it; a server older than the field sends none.
public sealed record PendingInterruptDto {
    [JsonPropertyName("request_id")] public string? RequestId { get; init; }
    [JsonPropertyName("answerable")] public bool? Answerable { get; init; }
    [JsonPropertyName("event")]      public SessionEventDto? Event { get; init; }
}
