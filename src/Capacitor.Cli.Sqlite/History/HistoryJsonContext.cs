using System.Text.Json.Serialization;
using Capacitor.Cli.Core.Transcripts;

namespace Capacitor.Cli.Sqlite.History;

[JsonSerializable(typeof(HistoryEnvelope))]
[JsonSerializable(typeof(SourceRow))]
[JsonSerializable(typeof(ControlRow))]
[JsonSerializable(typeof(DispatchRow))]
[JsonSerializable(typeof(CanonicalBatchAttachment))]
sealed partial class HistoryJsonContext : JsonSerializerContext;
