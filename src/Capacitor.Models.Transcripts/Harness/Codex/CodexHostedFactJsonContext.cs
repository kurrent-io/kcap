using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.Harness.Codex;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CodexHostedFactState))]
sealed partial class CodexHostedFactJsonContext : JsonSerializerContext;
