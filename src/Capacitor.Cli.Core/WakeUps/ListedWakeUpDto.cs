using System.Text.Json.Serialization;

namespace Capacitor.Cli.Core.WakeUps;

/// One wake-up as the server lists it. <see cref="State"/> is <c>pending</c>, <c>claimed</c>, <c>sent</c>,
/// <c>unconfirmed</c>, <c>confirmed</c>, <c>cancelled</c> or <c>dropped</c>; <see cref="Outcome"/> is a dropped
/// one's reason.
public sealed record ListedWakeUpDto {
    [JsonPropertyName("wakeup_id")]
    public Guid WakeUpId { get; init; }

    public string State { get; init; } = "";
    public DateTimeOffset FireAt { get; init; }
    public DateTimeOffset ScheduledAt { get; init; }
    public string Prompt { get; init; } = "";
    public string? Outcome { get; init; }
    public DateTimeOffset? SettledAt { get; init; }
}
