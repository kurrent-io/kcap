using Avalonia;
using Avalonia.Controls;

namespace Capacitor.App.Views;

/// Lays out the limits bar's three children: the account, its usage and the next reset. Usage always
/// keeps its width; when room runs out the reset goes first, then the account shortens.
public sealed class LimitsBarPanel : Panel {
    public static readonly StyledProperty<double> SpacingProperty = AvaloniaProperty.Register<LimitsBarPanel, double>(nameof(Spacing));

    static LimitsBarPanel() => AffectsMeasure<LimitsBarPanel>(SpacingProperty);

    public double Spacing {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) {
        var (account, usage, reset) = (Children[0], Children[1], Children[2]);
        var open = new Size(double.PositiveInfinity, availableSize.Height);
        foreach (var child in Children) child.Measure(open);

        var height = Children.Max(c => c.DesiredSize.Height);
        var beside = availableSize.Width - usage.DesiredSize.Width - Spacing;
        var full   = account.DesiredSize.Width;
        if (full + Spacing + reset.DesiredSize.Width > beside) reset.Measure(new Size(0, availableSize.Height));
        if (full > beside) account.Measure(new Size(Math.Max(0, beside), availableSize.Height));

        var width = Children.Sum(c => c.DesiredSize.Width) + 2 * Spacing;
        return new Size(Math.Min(width, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize) {
        var (account, usage, reset) = (Children[0], Children[1], Children[2]);
        account.Arrange(new Rect(0, 0, account.DesiredSize.Width, finalSize.Height));
        usage.Arrange(new Rect(account.DesiredSize.Width + Spacing, 0, usage.DesiredSize.Width, finalSize.Height));
        reset.Arrange(new Rect(finalSize.Width - reset.DesiredSize.Width, 0, reset.DesiredSize.Width, finalSize.Height));
        return finalSize;
    }
}
