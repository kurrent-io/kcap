using Avalonia;
using Avalonia.Media;

namespace Capacitor.App.Views;

public static class FocusOutline {
    public static readonly AttachedProperty<IBrush?> BrushProperty =
        AvaloniaProperty.RegisterAttached<Visual, IBrush?>("Brush", typeof(FocusOutline));

    public static IBrush? GetBrush(Visual visual) => visual.GetValue(BrushProperty);
    public static void SetBrush(Visual visual, IBrush? brush) => visual.SetValue(BrushProperty, brush);
}
