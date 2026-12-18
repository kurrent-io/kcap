using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// The collections a saved CodexRolloutContext keeps as one value each.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(CodexRolloutContext.ClusterMember[]))]
sealed partial class CodexStateJsonContext : JsonSerializerContext;
