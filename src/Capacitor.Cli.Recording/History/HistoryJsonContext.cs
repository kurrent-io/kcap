using System.Text.Json.Serialization;

namespace Capacitor.Cli.Recording.History;

[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(HistoryBlock))]
sealed partial class HistoryJsonContext : JsonSerializerContext;
