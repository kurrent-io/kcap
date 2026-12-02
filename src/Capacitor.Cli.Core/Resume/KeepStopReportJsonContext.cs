using System.Text.Json.Serialization;

namespace Capacitor.Cli.Core.Resume;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(UnkeptAgent[]))]
public partial class KeepStopReportJsonContext : JsonSerializerContext;
