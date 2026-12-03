using System.Text.Json.Serialization;

namespace Capacitor.Cli.Core.WakeUps;

/// A session's open wake-ups and those settled in the last day, by fire time.
public sealed record ListWakeUpsDto {
    [JsonPropertyName("wakeups")]
    public IReadOnlyList<ListedWakeUpDto> WakeUps { get; init; } = [];
}
