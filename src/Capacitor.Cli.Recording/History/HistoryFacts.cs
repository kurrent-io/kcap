using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using Capacitor.Cli.Core.Transcripts;
using Capacitor.Cli.Recording.Capture;
using Capacitor.Models.Transcripts.Harness.Codex;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;
using SchemaUsageApplied = Kurrent.Agent.Schema.Events.UsageApplied;

namespace Capacitor.Cli.Recording.History;

/// <summary>What a transcript line says beyond the events its projection returns, as events of their own. A batch folds a
/// usage or an amendment into an event it still holds; history commits an event once, so each of these names its target
/// instead, and a reader applies it. The ids follow from the source alone: they are stored, so their derivation is
/// fixed.</summary>
/// <remarks>The agent schema has no event for a title, a turn's end, a lost line or a detail added to anything but a tool
/// result. Those take the <c>Local</c> types, which no server reads.</remarks>
static class HistoryFacts {
    public const string TitleSeen     = "LocalTitleSeen";
    public const string TurnEnded     = "LocalTurnEnded";
    public const string CaptureLost   = "LocalCaptureLost";
    public const string EventAmended  = "LocalEventAmended";

    /// <summary>Where a usage keeps what its schema has no slot for.</summary>
    const string CacheCreation = "cache_creation_input_tokens";

    static readonly JsonFormatter Formatter = new(JsonFormatter.Settings.Default.WithPreserveProtoFieldNames(true));

    /// <summary>One response's usage with every event it covers, whether or not any of them is still at hand.</summary>
    public static CanonicalBatchEvent Usage(Models.Transcripts.UsageApplied applied, CanonicalEvent evt, int line) {
        var fact = new SchemaUsageApplied {
            AnchorEventId = Id(applied.AnchorEventId), Usage = applied.Usage.Clone(), Timestamp = Timestamp.FromDateTimeOffset(evt.Timestamp),
        };

        if (applied.CacheCreationTokens is { } written) (fact.Usage.AdditionalCounts ??= new()).Fields[CacheCreation] = Value.ForNumber(written);
        fact.Targets.AddRange(applied.Targets.Select(t => new UsageAttributionTarget { EventId = Id(t.EventId), IsEcho = t.IsEcho }));

        return Event(CanonicalEventTypes.UsageApplied, fact, evt.EventId, line, (evt.Timestamp, evt.RecordTimestamp));
    }

    public static CanonicalBatchEvent Amendment(EventAmendment amendment, int line, (DateTimeOffset At, string? Record) time) {
        var id     = TranscriptIds.Sibling(amendment.TargetEventId, $"amended:{string.Join('+', amendment.Extension.Fields.Keys.Order(StringComparer.Ordinal))}:{line}");
        var target = Id(amendment.TargetEventId);

        // Codex times a turn on its first event, and that is never a tool's result.
        var isResult = amendment.Extension.Fields.Keys.All(field => field is CodexExtension.Exec or CodexExtension.Patch);

        if (isResult) {
            var amended = new ToolResultAmended { TargetEventId = target, Timestamp = Timestamp.FromDateTimeOffset(time.At) };
            amended.Extensions[amendment.Slug] = amendment.Extension;

            return Event(nameof(ToolResultAmended), amended, id, line, time);
        }

        return Local(EventAmended, id, line, time, writer => {
            writer.WriteString("target_event_id", target);
            writer.WritePropertyName("extensions");
            writer.WriteStartObject();
            writer.WritePropertyName(amendment.Slug);
            writer.WriteRawValue(Formatter.Format(amendment.Extension));
            writer.WriteEndObject();
        });
    }

    public static CanonicalBatchEvent Title(TitleSighting title, int line, string text, (DateTimeOffset At, string? Record) time) =>
        Local(TitleSeen, OfLine(line, text, "title"), line, time, writer => {
            writer.WriteString("kind", title.Kind);
            writer.WriteString("title", title.Title);
            if (title.OwnTime is { } own) writer.WriteString("own_time", own);
            if (title.Legacy) writer.WriteBoolean("legacy", true);
        });

    public static CanonicalBatchEvent TurnEnd(int line, string text, (DateTimeOffset At, string? Record) time) =>
        Local(TurnEnded, OfLine(line, text, "turn-end"), line, time, static _ => { });

    /// <param name="marker">What capture put in the line's place. A transcript can hold a line of the same shape, so only
    /// what a marker is known to say is kept of it.</param>
    public static CanonicalBatchEvent Loss(int line, string marker, (DateTimeOffset At, string? Record) time) =>
        Local(CaptureLost, OfLine(line, marker, "capture-loss"), line, time, writer => {
            using var document = JsonDocument.Parse(marker);
            var       said     = document.RootElement;

            writer.WriteStartObject("marker");
            writer.WriteString("type", said.Str("type"));
            if (said.Num("version") is { } version) writer.WriteNumber("version", version);
            if (said.Str("reason") is { } reason && LossReasons.Contains(reason)) writer.WriteString("reason", reason);
            if (said.Num("input_utf16_length") is { } length) writer.WriteNumber("input_utf16_length", length);
            if (said.Num("input_utf8_bytes") is { } bytes) writer.WriteNumber("input_utf8_bytes", bytes);
            writer.WriteEndObject();
        });

    static readonly FrozenSet<string> LossReasons =
        System.Enum.GetValues<RedactionLossReason>().Select(CaptureLossMarker.ReasonName).ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The line's place joins its bytes, because a line without an id can say the same thing twice.</summary>
    static Guid OfLine(int line, string text, string fact) => TranscriptIds.Sibling(TranscriptIds.ClaudeFallback(line, text), fact);

    static string Id(Guid id) => id.ToString("N");

    static CanonicalBatchEvent Event(string type, IMessage payload, Guid id, int line, (DateTimeOffset At, string? Record) time) =>
        Event(type, Parse(Encoding.UTF8.GetBytes(Formatter.Format(payload))), id, line, time);

    static CanonicalBatchEvent Local(string type, Guid id, int line, (DateTimeOffset At, string? Record) time, Action<Utf8JsonWriter> write) {
        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer)) {
            writer.WriteStartObject();
            write(writer);
            writer.WriteString("timestamp", time.At);
            writer.WriteEndObject();
        }

        return Event(type, Parse(buffer.ToArray()), id, line, time);
    }

    static CanonicalBatchEvent Event(string type, JsonElement payload, Guid id, int line, (DateTimeOffset At, string? Record) time) =>
        new() { Type = type, Payload = payload, EventId = id, Line = line, Timestamp = time.At, RecordTimestamp = time.Record };

    static JsonElement Parse(byte[] json) {
        using var document = JsonDocument.Parse(json);

        return document.RootElement.Clone();
    }
}
