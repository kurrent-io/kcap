using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Capacitor.App.ViewModels.GroupChats;

namespace Capacitor.App.Views;

/// Lays the crew bar's chips on one line. Every chip shows while they fit; past that the idle guests' chips fold into
/// the "N idle" chip, which shows only then. The line never wraps: what still does not fit is clipped. A folded chip is
/// laid out of sight, disabled and out of the accessibility tree rather than made invisible, which would re-enter layout.
public sealed class CrewBarPanel : Panel {
    static CrewBarPanel() => ClipToBoundsProperty.OverrideDefaultValue<CrewBarPanel>(true);

    public static readonly StyledProperty<double> SpacingProperty = AvaloniaProperty.Register<CrewBarPanel, double>(nameof(Spacing), 6);

    public double Spacing {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    /// Whether the idle guests are folded at the last measure.
    public bool Folded { get; private set; }

    static bool IsIdleGuest(Control child) => child.DataContext is CrewChip { IsIdleGuest: true };

    static bool IsSummary(Control child) => child.DataContext is CrewIdleSummary;

    protected override Size MeasureOverride(Size availableSize) {
        var height = 0.0;
        foreach (var child in Children) {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }

        Folded = RowWidth(c => !IsSummary(c)) > availableSize.Width;
        var shown = RowWidth(Shows);
        return new Size(double.IsInfinity(availableSize.Width) ? shown : Math.Min(shown, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize) {
        var x = 0.0;
        foreach (var child in Children) {
            var shows = Shows(child);
            child.IsEnabled = shows;
            AutomationProperties.SetAccessibilityView(child, shows ? AccessibilityView.Default : AccessibilityView.Raw);
            if (!shows) {
                child.Arrange(new Rect(-child.DesiredSize.Width - 10_000, 0, child.DesiredSize.Width, finalSize.Height));
                continue;
            }
            child.Arrange(new Rect(x, 0, child.DesiredSize.Width, finalSize.Height));
            x += child.DesiredSize.Width + Spacing;
        }
        return finalSize;
    }

    bool Shows(Control child) => Folded ? !IsIdleGuest(child) : !IsSummary(child);

    double RowWidth(Func<Control, bool> included) {
        var shown = Children.Where(included).ToList();
        return shown.Sum(c => c.DesiredSize.Width) + Math.Max(0, shown.Count - 1) * Spacing;
    }
}
