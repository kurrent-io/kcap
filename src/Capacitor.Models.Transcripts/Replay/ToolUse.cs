using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Replay;

/// One invocation: what was asked, what it last reported, how it ended. It has one approval and one result however many
/// operations it requested, and only <see cref="ToolResultDetails.AppliedChanges"/> says what changed.
public sealed record ToolUse(ToolUseKey Key) {
    /// The request without anything that contradicts it. Null for a result with no call.
    public ToolCallInfo? Call { get; init; }

    public required DateTimeOffset At { get; init; }

    public required ToolUseState State { get; init; }

    public ToolUseGap Gap { get; init; }

    public ToolProgress? Progress { get; init; }

    public ToolUseResult? Result { get; init; }

    public ToolEndpoint? Endpoint { get; init; }

    /// The call this one ran inside, when its record names it.
    public ToolUseKey? Parent { get; init; }

    public IReadOnlyList<ToolInterrupt> Interrupts { get; init; } = [];
}
