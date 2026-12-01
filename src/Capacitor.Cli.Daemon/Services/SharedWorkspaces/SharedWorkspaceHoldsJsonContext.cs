using System.Text.Json.Serialization;

namespace Capacitor.Cli.Daemon.Services.SharedWorkspaces;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(SharedWorkspaceHolds.Document))]
internal sealed partial class SharedWorkspaceHoldsJsonContext : JsonSerializerContext;
