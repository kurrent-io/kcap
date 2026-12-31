using Capacitor.Cli.Core;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Transcripts;

namespace Capacitor.Cli.Recording.History;

/// <summary>One source's projection as history drives it: line by line, with no batch boundary, so what a line produces
/// never depends on which lines were read or committed together with it.</summary>
sealed class HistoryProjection {
    readonly HistorySource         _source;
    readonly ITranscriptProjection _projection;
    readonly ILineSignalReader     _signals;
    readonly TranscriptContext     _context;

    /// <summary>Starts before the source's first line.</summary>
    public HistoryProjection(HistorySource source) {
        _source     = source;
        _projection = TranscriptProjection.For(source.Vendor) ?? throw Unsupported(source.Vendor);
        _signals    = TranscriptSignals.For(source.Vendor) ?? throw Unsupported(source.Vendor);
        _context    = _projection.CreateContext(source.SessionId, source.AgentId);

        StateVersion = _context.StateVersion ?? throw Unsupported(source.Vendor);
    }

    /// <summary>Continues where <paramref name="checkpoint"/> was saved, or is null when another version of the state was:
    /// only reading the source up to there again makes one this build reads.</summary>
    /// <exception cref="HistoryException">The saved state is damaged.</exception>
    public static HistoryProjection? Restore(HistorySource source, SourceCheckpoint checkpoint) {
        var projection = new HistoryProjection(source);

        // Nothing has been read, so there is nothing to restore.
        if (checkpoint is { StateVersion: 0, Cursor.NextLine: 0 }) return projection;
        if (checkpoint.StateVersion != projection.StateVersion) return null;

        try {
            projection._context.RestoreState(checkpoint.State);
        } catch (FormatException e) {
            throw new HistoryException(HistoryBlockReason.CheckpointUnusable, $"The saved state cannot be read: {e.Message}", e);
        }

        return projection;
    }

    public static bool Supports(string vendor) =>
        CanonicalVendors.Contains(vendor) && TranscriptProjection.For(vendor)?.CreateContext("", null).StateVersion is not null;

    static HistoryException Unsupported(string vendor) => new(HistoryBlockReason.CheckpointUnusable, $"A {vendor} projection cannot be saved");

    public int StateVersion { get; }

    public Dictionary<string, string> Save() {
        var state = new Dictionary<string, string>(StringComparer.Ordinal);
        _context.SaveState(state);

        return state;
    }

    /// <summary>The events of one captured line, in the order a reader needs them: what the line records, then what it says
    /// about them or about earlier ones.</summary>
    /// <param name="stampFor">Who sent the line's message. Asked about a lost line too: whoever
    /// answers keeps its place by the lines, though only an event can carry the answer.</param>
    public List<CanonicalBatchEvent> Project(string line, int number, DateTimeOffset receivedAt, Func<LineStamp?> stampFor) {
        var read = _signals.Read(line, _source.SessionId, _source.AgentId);
        var time = TranscriptTime.Resolve(read.Timestamp, receivedAt);

        var stamp = stampFor();

        if (CaptureLossLine.Is(line)) return [HistoryFacts.Loss(number, line, time)];

        var result = _projection.Project(line, number, receivedAt, _context);
        if (result.Rejected is not null) return [];

        List<CanonicalBatchEvent> events = [];
        List<CanonicalBatchEvent> usages = [];

        foreach (var e in result.Events) {
            if (e.Payload is UsageApplied applied) {
                usages.Add(HistoryFacts.Usage(applied, e, number));
                continue;
            }

            var wire = stamp is { } placed && e.EventType == CanonicalEventTypes.UserMessageReceived ? CanonicalBatchStamp.Of(placed) : null;
            if (wire is not null) stamp = null;
            events.Add(CanonicalBatchEvent.Of(e, e.LineNumber ?? number, wire));
        }

        events.AddRange(result.Amendments.Select(amendment => HistoryFacts.Amendment(amendment, number, time)));
        events.AddRange(usages);
        if (read.Title is { } title) events.Add(HistoryFacts.Title(title, number, line, time));
        if (read.EndsTurn) events.Add(HistoryFacts.TurnEnd(number, line, time));

        return events;
    }
}
