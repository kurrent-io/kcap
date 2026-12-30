using System.Text.Json;

namespace Capacitor.Models.Transcripts.Facts;

/// A fact projection over a source of one JSON object per line.
public abstract class LineFactProjection<TContext> : IFactProjection where TContext : FactContext {
    public abstract FactContext CreateContext(string sessionId, string? agentId);

    public FactContext? Restore(string sessionId, string? agentId, string saved) {
        try {
            return Load(sessionId, agentId, saved);
        } catch (JsonException) {
            return null;
        }
    }

    public ProjectionResult Project(string line, int lineNumber, DateTimeOffset receivedAt, FactContext context) =>
        TranscriptLine.Read(line, root => Project(root, new(line, lineNumber, receivedAt), (TContext)context));

    public IReadOnlyList<CanonicalEvent> Finish(FactContext context) => Finish((TContext)context);

    protected abstract TContext? Load(string sessionId, string? agentId, string saved);

    protected abstract ProjectionResult Project(JsonElement root, FactLine line, TContext context);

    protected virtual IReadOnlyList<CanonicalEvent> Finish(TContext context) => [];
}
