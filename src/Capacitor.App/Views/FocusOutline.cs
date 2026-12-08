using Avalonia;
using Avalonia.Media;

namespace Capacitor.App.Views;

public static class FocusOutline {
    public static readonly AttachedProperty<IBrush?> BrushProperty =
        AvaloniaProperty.RegisterAttached<Visual, IBrush?>("Brush", typeof(FocusOutline));

    public static readonly AttachedProperty<Thickness> InsetProperty =
        AvaloniaProperty.RegisterAttached<Visual, Thickness>("Inset", typeof(FocusOutline));

    public static Thickness GetInset(Visual visual) => visual.GetValue(InsetProperty);
    public static void SetInset(Visual visual, Thickness inset) => visual.SetValue(InsetProperty, inset);

    public static IBrush? GetBrush(Visual visual) => visual.GetValue(BrushProperty);
    public static void SetBrush(Visual visual, IBrush? brush) => visual.SetValue(BrushProperty, brush);
}
