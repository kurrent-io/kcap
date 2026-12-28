using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.Harness.Codex;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CodexFactState))]
sealed partial class CodexFactJsonContext : JsonSerializerContext;
