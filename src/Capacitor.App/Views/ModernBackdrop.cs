using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;

namespace Capacitor.App.Views;

/// Ambient radial light field painted behind floating glass chrome in Modern mode; hidden in Classic
/// and under higher contrast or reduced transparency so neither pays layout or render cost.
public sealed class ModernBackdrop : Control {
    static readonly IBrush LightPrimaryGlow = CreateGlow(Color.FromArgb(0x11, 0x6D, 0x1E, 0x40));
    static readonly IBrush LightSecondaryGlow = CreateGlow(Color.FromArgb(0x12, 0x31, 0x5A, 0xA3));
    static readonly IBrush LightHorizonSheen = new ImmutableLinearGradientBrush(
        [new ImmutableGradientStop(0, Color.FromArgb(0x68, 0xFF, 0xFF, 0xFF)), new ImmutableGradientStop(1, Colors.Transparent)],
        startPoint: new RelativePoint(0.5, 0, RelativeUnit.Relative),
        endPoint: new RelativePoint(0.5, 1, RelativeUnit.Relative));

    static ImmutableRadialGradientBrush CreateGlow(Color center) => new(
        [new ImmutableGradientStop(0, center), new ImmutableGradientStop(1, Colors.Transparent)],
        center: new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        gradientOrigin: new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        radiusX: new RelativeScalar(0.5, RelativeUnit.Relative),
        radiusY: new RelativeScalar(0.5, RelativeUnit.Relative));

    public ModernBackdrop() {
        IsHitTestVisible = false;
        Focusable = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public override void Render(DrawingContext context) {
        base.Render(context);
        if (ActualThemeVariant == ThemeVariant.Dark) return;
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;

        var radius = Math.Max(w, h) * 0.52;
        context.DrawEllipse(LightPrimaryGlow, null, new Point(w * 0.14, h * 0.12), radius, radius * 0.78);
        context.DrawEllipse(LightSecondaryGlow, null, new Point(w * 0.86, h * 0.88), radius * 0.9, radius * 0.72);
        context.FillRectangle(LightHorizonSheen, new Rect(0, 0, w, Math.Min(140, h * 0.24)));
    }
}
