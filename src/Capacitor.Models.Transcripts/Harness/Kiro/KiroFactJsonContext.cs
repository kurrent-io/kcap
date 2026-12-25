using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.Harness.Kiro;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(KiroFactState))]
sealed partial class KiroFactJsonContext : JsonSerializerContext;
