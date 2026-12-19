namespace Capacitor.Models.ToolViews;

/// <paramref name="Left"/> counts the previews the limit left out.
public sealed record ToolSection(ToolSectionKind Kind, IReadOnlyList<ToolPreview> Previews, int Left = 0);
