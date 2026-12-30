using System.Text.Json.Serialization;

namespace Capacitor.Models.ToolViews;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ToolView))]
[JsonSerializable(typeof(IReadOnlyList<ToolView>))]
public sealed partial class ToolViewJsonContext : JsonSerializerContext;
