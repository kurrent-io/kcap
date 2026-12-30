using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

/// <summary>One slash command a hosted agent's harness offers, as its daemon reported it.</summary>
public sealed record AgentSlashCommandDto {
    [JsonPropertyName("name")]          public required string Name { get; init; }
    [JsonPropertyName("description")]   public string? Description { get; init; }
    [JsonPropertyName("argument_hint")] public string? ArgumentHint { get; init; }
    /// Absent from a server that does not keep it, and where the harness does not say.
    [JsonPropertyName("built_in")]      public bool? BuiltIn { get; init; }
}
