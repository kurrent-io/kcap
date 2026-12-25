using Kurrent.Agent.Schema;

namespace Capacitor.Models.Transcripts.Replay;

/// Tokens counted once. <paramref name="Id"/> is the event that attributes them.
public sealed record UsageCharge(RecordingSource Source, Guid Id, TokenUsage Usage) {
    /// The one event that carries the charge; null for tokens the source reports for no event in particular.
    public Guid? Charged { get; init; }

    /// Events of the same response, which show the same counts and add nothing.
    public IReadOnlyList<Guid> Echoes { get; init; } = [];
}
