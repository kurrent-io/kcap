using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Capacitor.App.Views;

/// Session panes and further splits, side by side or stacked. A part's weight is its share of the room.
public sealed class PaneSplit(Orientation orientation) : Grid {
    public const double MinPaneWidth = 360;
    public const double MinPaneHeight = 240;

    // The splitters sit in zero-width tracks and overhang the parts, so panes keep the islands' own gap.
    const double SplitterReach = 6;

    public Orientation Orientation { get; } = orientation;

    bool Horizontal => Orientation is Orientation.Horizontal;

    public (Control Part, double Weight)[] Parts =>
        [.. Children.Where(child => child is not GridSplitter).OrderBy(Track).Select(part => (part, Weight(part)))];

    /// A part already here stays attached, so the views in its panes keep their state.
    public void Lay(IReadOnlyList<(Control Part, double Weight)> parts) {
        foreach (var child in Children.ToArray())
            if (child is GridSplitter || !parts.Any(p => p.Part == child)) Children.Remove(child);
        ColumnDefinitions.Clear();
        RowDefinitions.Clear();
        for (var i = 0; i < parts.Count; i++) {
            if (i > 0) Place(Splitter(), new GridLength(0));
            Place(parts[i].Part, new GridLength(parts[i].Weight, GridUnitType.Star));
        }
        Fit();
    }

    public void Swap(Control old, Control replacement) {
        SetColumn(replacement, GetColumn(old));
        SetRow(replacement, GetRow(old));
        Children[Children.IndexOf(old)] = replacement;
        Fit();
    }

    int Track(Control part) => Horizontal ? GetColumn(part) : GetRow(part);

    double Weight(Control part) => Horizontal ? ColumnDefinitions[GetColumn(part)].Width.Value : RowDefinitions[GetRow(part)].Height.Value;

    void Place(Control child, GridLength length) {
        var track = Horizontal ? ColumnDefinitions.Count : RowDefinitions.Count;
        if (Horizontal) ColumnDefinitions.Add(new ColumnDefinition(length));
        else RowDefinitions.Add(new RowDefinition(length));
        SetColumn(child, Horizontal ? track : 0);
        SetRow(child, Horizontal ? 0 : track);
        if (!Children.Contains(child)) Children.Add(child);
    }

    // A nested split's minimum comes from its parts, so a change inside it sizes every split around it again.
    void Fit() {
        foreach (var (part, _) in Parts) {
            var min = Min(part, Horizontal);
            if (Horizontal) ColumnDefinitions[GetColumn(part)].MinWidth = min;
            else RowDefinitions[GetRow(part)].MinHeight = min;
        }
        (Parent as PaneSplit)?.Fit();
    }

    // Along a split its parts' minimums add up; across it, the largest one holds.
    static double Min(Control part, bool horizontal) {
        if (part is not PaneSplit split) return horizontal ? MinPaneWidth : MinPaneHeight;
        var mins = split.Parts.Select(p => Min(p.Part, horizontal)).ToArray();
        return mins.Length == 0 ? 0 : split.Horizontal == horizontal ? mins.Sum() : mins.Max();
    }

    GridSplitter Splitter() {
        var splitter = new GridSplitter {
            ResizeDirection = Horizontal ? GridResizeDirection.Columns : GridResizeDirection.Rows,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            Margin = Horizontal ? new Thickness(-SplitterReach, 0) : new Thickness(0, -SplitterReach),
            ZIndex = 1,
            Classes = { "sidebarSplitter" },
        };
        AutomationProperties.SetName(splitter, "Resize panes");
        splitter.DoubleTapped += (_, _) => {
            var parts = Parts;
            var even = parts.Average(p => p.Weight);
            Lay([.. parts.Select(p => (p.Part, even))]);
        };
        return splitter;
    }
}
