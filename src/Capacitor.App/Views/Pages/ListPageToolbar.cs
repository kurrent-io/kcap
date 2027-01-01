using Avalonia;
using Avalonia.Controls;

namespace Capacitor.App.Views.Pages;

/// A list page's search box (first child) with its filters (second) at the right. The filters keep
/// FiltersWidth whatever is picked, and give way only once the search box would be narrower than it can be used.
public sealed class ListPageToolbar : Panel {
    const double Gap = 8;
    const double MinSearchWidth = 200;

    public static readonly StyledProperty<double> FiltersWidthProperty =
        AvaloniaProperty.Register<ListPageToolbar, double>(nameof(FiltersWidth));

    public double FiltersWidth { get => GetValue(FiltersWidthProperty); set => SetValue(FiltersWidthProperty, value); }

    static ListPageToolbar() {
        AffectsMeasure<ListPageToolbar>(FiltersWidthProperty);
    }

    (double Search, double Filters) Widths(double available) {
        var filters = Math.Clamp(available - MinSearchWidth - Gap, 0, FiltersWidth);
        return (Math.Max(0, filters > 0 ? available - filters - Gap : available), filters);
    }

    protected override Size MeasureOverride(Size availableSize) {
        var (search, filters) = Widths(availableSize.Width);
        Children[0].Measure(new Size(search, availableSize.Height));
        Children[1].Measure(new Size(filters, availableSize.Height));
        return new Size(Children[0].DesiredSize.Width + Children[1].DesiredSize.Width,
            Math.Max(Children[0].DesiredSize.Height, Children[1].DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize) {
        var (search, filters) = Widths(finalSize.Width);
        Children[0].Arrange(new Rect(0, 0, search, finalSize.Height));
        Children[1].Arrange(new Rect(finalSize.Width - filters, 0, filters, finalSize.Height));
        return finalSize;
    }
}
