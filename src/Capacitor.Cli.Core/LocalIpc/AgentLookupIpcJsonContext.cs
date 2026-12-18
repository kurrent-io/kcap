using System.Text.Json.Serialization;
using Capacitor.Cli.Core.Files;

namespace Capacitor.Cli.Core.LocalIpc;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CommandsQueryDto))]
[JsonSerializable(typeof(CommandsQueryReplyDto))]
[JsonSerializable(typeof(FilesQueryDto))]
[JsonSerializable(typeof(FileSearchResult))]
public partial class AgentLookupIpcJsonContext : JsonSerializerContext;
