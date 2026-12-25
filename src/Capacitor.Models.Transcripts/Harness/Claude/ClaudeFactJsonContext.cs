using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.Harness.Claude;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ClaudeFactState))]
sealed partial class ClaudeFactJsonContext : JsonSerializerContext;
