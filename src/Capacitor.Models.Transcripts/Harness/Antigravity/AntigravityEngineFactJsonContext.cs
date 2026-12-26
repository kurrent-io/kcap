using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.Harness.Antigravity;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AntigravityEngineFactState))]
sealed partial class AntigravityEngineFactJsonContext : JsonSerializerContext;
