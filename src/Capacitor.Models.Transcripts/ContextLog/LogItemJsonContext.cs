using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.ContextLog;

[JsonSerializable(typeof(LogItem))]
[JsonSerializable(typeof(LogItem[]))]
[JsonSourceGenerationOptions(AllowOutOfOrderMetadataProperties = true)]
public sealed partial class LogItemJsonContext : JsonSerializerContext;
