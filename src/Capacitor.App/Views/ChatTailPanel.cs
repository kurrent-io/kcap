using Avalonia;
using Avalonia.Controls;

namespace Capacitor.App.Views;

/// Stacks the transcript and its live note in one column of at most <see cref="ColumnWidth"/>,
/// centred in the scroll viewport, with optional top and bottom scroll-under insets.
public sealed class ChatTailPanel : Panel {
    public static readonly StyledProperty<double> ColumnWidthProperty =
        AvaloniaProperty.Register<ChatTailPanel, double>(nameof(ColumnWidth), double.PositiveInfinity);

    public static readonly StyledProperty<double> TopInsetProperty =
        AvaloniaProperty.Register<ChatTailPanel, double>(nameof(TopInset));

    public static readonly StyledProperty<double> BottomInsetProperty =
        AvaloniaProperty.Register<ChatTailPanel, double>(nameof(BottomInset));

    static ChatTailPanel() {
        AffectsMeasure<ChatTailPanel>(ColumnWidthProperty, TopInsetProperty, BottomInsetProperty);
        AffectsArrange<ChatTailPanel>(TopInsetProperty, BottomInsetProperty);
    }

    public double ColumnWidth {
        get => GetValue(ColumnWidthProperty);
        set => SetValue(ColumnWidthProperty, value);
    }

    public double TopInset {
        get => GetValue(TopInsetProperty);
        set => SetValue(TopInsetProperty, value);
    }

    public double BottomInset {
        get => GetValue(BottomInsetProperty);
        set => SetValue(BottomInsetProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) {
        var column = Math.Min(availableSize.Width, ColumnWidth);
        var width = 0.0;
        var height = Math.Max(0, TopInset) + Math.Max(0, BottomInset);
        foreach (var child in Children) {
            child.Measure(new Size(column, double.PositiveInfinity));
            width = Math.Max(width, child.DesiredSize.Width);
            height += child.DesiredSize.Height;
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize) {
        var column = Math.Min(finalSize.Width, ColumnWidth);
        var x = (finalSize.Width - column) / 2;
        var y = Math.Max(0, TopInset);
        foreach (var child in Children) {
            child.Arrange(new Rect(x, y, column, child.DesiredSize.Height));
            y += child.DesiredSize.Height;
        }
        return finalSize;
    }
}
