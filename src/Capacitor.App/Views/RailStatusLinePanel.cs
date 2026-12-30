using Avalonia;
using Avalonia.Controls;

namespace Capacitor.App.Views;

/// A rail row's status line: the first child takes the width its content needs, the second whatever is
/// left. The first never takes the last <see cref="Reserved"/> of the line, so something laid over the
/// second always has at least that much room.
public sealed class RailStatusLinePanel : Panel {
    public static readonly StyledProperty<double> ReservedProperty =
        AvaloniaProperty.Register<RailStatusLinePanel, double>(nameof(Reserved));

    static RailStatusLinePanel() => AffectsMeasure<RailStatusLinePanel>(ReservedProperty);

    public double Reserved {
        get => GetValue(ReservedProperty);
        set => SetValue(ReservedProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) {
        if (Children is not [var lead, var rest]) return default;
        lead.Measure(availableSize.WithWidth(Math.Max(0, availableSize.Width - Reserved)));
        rest.Measure(availableSize.WithWidth(Reserved));
        return new(lead.DesiredSize.Width + Reserved, Math.Max(lead.DesiredSize.Height, rest.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize) {
        if (Children is not [var lead, var rest]) return finalSize;
        var leadWidth = Math.Min(lead.DesiredSize.Width, finalSize.Width);
        lead.Arrange(new Rect(0, 0, leadWidth, finalSize.Height));
        rest.Arrange(new Rect(leadWidth, 0, finalSize.Width - leadWidth, finalSize.Height));
        return finalSize;
    }
}
