using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Replay;

/// A call's final result with every later correction applied. The body, the time and the origin are the original's.
public sealed record ToolUseResult(Guid EventId, DateTimeOffset At, string Body) {
    /// A <see cref="Tools.ToolTerms.Outcome"/>. Null on a result recorded before outcomes were, which is not a success.
    public string? Outcome { get; init; }

    public string? Origin { get; init; }

    public ToolResultDetails? Details { get; init; }

    public required IReadOnlyDictionary<string, Struct> Extensions { get; init; }

    /// The corrections applied, in order.
    public IReadOnlyList<Guid> Amendments { get; init; } = [];
}
