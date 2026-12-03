using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed record LaunchFailureDetailsDto([property: JsonPropertyName("details")] string? Details);
