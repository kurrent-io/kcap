namespace Capacitor.Models.ToolViews;

/// How much of a row's detail to return. What is cut is always flagged, and the recorded original stays available.
public sealed record ToolViewLimits(int Previews = 8, int PreviewLength = 2048) {
    public static readonly ToolViewLimits Default = new();
}
