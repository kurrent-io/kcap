namespace Capacitor.Models.ToolViews;

/// One piece of plain text. <paramref name="IsCut"/> when only its start is here.
public sealed record ToolPreview(string? Label, string Text, bool IsCut = false);
