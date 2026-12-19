namespace Capacitor.Models.ToolViews;

/// One action in the three forms a row takes: finished, under way, and as the thing that failed.
/// <paramref name="Alone"/> completes the first two when there is no target to name.
sealed record ToolPhrase(ToolRowCategory Category, string Past, string Running, string Noun, string? Target = null, string? Alone = null) {
    /// Distinct things the target stands for; above one, a request that did not succeed says it only asked for them.
    public int Files { get; init; }
}
