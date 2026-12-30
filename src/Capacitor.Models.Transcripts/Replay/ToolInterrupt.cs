using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Replay;

/// A request for a decision or an answer, and what was decided, as recorded. It is history: an unresolved one does not
/// show that anyone is still waiting, and an approval does not show that the call ran.
public sealed record ToolInterrupt(RecordingSource Source, Guid EventId, InterruptIssued Issued) {
    public InterruptResolved? Resolved { get; init; }

    /// The call it was about, when the record identifies one.
    public ToolUseKey? Call { get; init; }
}
