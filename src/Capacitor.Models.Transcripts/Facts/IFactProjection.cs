namespace Capacitor.Models.Transcripts.Facts;

/// One transcript line in, immutable facts out, for a recorder that appends each fact once and never revises it. The
/// events and ids of <see cref="ITranscriptProjection"/>, with each call's request and each result's outcome in the typed
/// fields. What that projection stamps onto earlier events comes as an event of its own: a correction as a
/// `ToolResultAmended`, a charge as a `UsageApplied`. So neither <see cref="ProjectionResult.Amendments"/> nor
/// <see cref="CanonicalEvent.Usage"/> is ever set. Nothing here knows about batches: the facts are the same wherever the
/// recorder cuts the stream.
/// A context remembers only so much, so a line repeated long after can give its facts again: the same ids, but maybe
/// another time or reference to a call. The fact appended first stands. To read a source again from further back, restore
/// the state that was saved there.
public interface IFactProjection {
    FactContext CreateContext(string sessionId, string? agentId);

    /// The context <see cref="FactContext.Save"/> was called on, to go on from the line after it. Null when the state is
    /// not one this version reads; the source must then be replayed from its start.
    FactContext? Restore(string sessionId, string? agentId, string saved);

    ProjectionResult Project(string line, int lineNumber, DateTimeOffset receivedAt, FactContext context);

    /// What was held for a later line, once the source has ended for good. Not for a pause: a line that arrives after
    /// this finds nothing to complete.
    IReadOnlyList<CanonicalEvent> Finish(FactContext context);
}
