using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.Harness.OpenCode;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(OpenCodeFactState))]
sealed partial class OpenCodeFactJsonContext : JsonSerializerContext;
