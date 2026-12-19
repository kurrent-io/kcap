namespace Capacitor.Models.Transcripts.Replay;

/// The tool uses, decisions and charges in a set of recorded events. Each source's uses are in stream order.
public sealed record ToolHistory(
        IReadOnlyList<ToolUse>         Uses,
        IReadOnlyList<ToolInterrupt>   Interrupts,
        IReadOnlyList<UsageCharge>     Charges
    ) {
    /// References whose target is not among the loaded events. The target may still arrive.
    public required IReadOnlyList<ReplayReference> Unresolved { get; init; }

    /// References no later event can make valid.
    public required IReadOnlyList<ReplayReference> Rejected { get; init; }
}
