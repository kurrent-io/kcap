using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Styling;
using Capacitor.App.Services;
using SkiaSharp;

namespace Capacitor.App.Views;

/// Hybrid ambient background for the Launcher island in Modern mode: a quiet off-axis corner color field
/// paired with an architectural micro-dot matrix around the Goal Card that softly blooms on focus.
/// Hidden in Classic, higher contrast, and reduced transparency via <c>Design/Modern.axaml</c>.
public sealed class LauncherBackdrop : Control {
    static readonly TimeSpan BloomInDuration = TimeSpan.FromMilliseconds(420);
    static readonly TimeSpan BloomOutDuration = TimeSpan.FromMilliseconds(320);

    public static readonly StyledProperty<bool> FocusActiveProperty =
        AvaloniaProperty.Register<LauncherBackdrop, bool>(nameof(FocusActive));

    double _bloom;
    double _bloomStart;
    double _bloomTarget;
    TimeSpan? _animStart;
    bool _animating;

    static LauncherBackdrop() => AffectsRender<LauncherBackdrop>(FocusActiveProperty);

    public LauncherBackdrop() {
        IsHitTestVisible = false;
        Focusable = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public bool FocusActive {
        get => GetValue(FocusActiveProperty);
        set => SetValue(FocusActiveProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
        base.OnPropertyChanged(change);
        if (change.Property != FocusActiveProperty) return;
        var target = change.GetNewValue<bool>() ? 1.0 : 0.0;
        if (ReducedMotion.IsOn || TopLevel.GetTopLevel(this) is not { } top || !IsEffectivelyVisible) {
            _animating = false;
            _animStart = null;
            _bloom = _bloomTarget = target;
            InvalidateVisual();
            return;
        }
        _bloomStart = _bloom;
        _bloomTarget = target;
        _animStart = null;
        if (!_animating) {
            _animating = true;
            top.RequestAnimationFrame(StepBloom);
        }
    }

    void StepBloom(TimeSpan frameTime) {
        if (!_animating) return;
        if (ReducedMotion.IsOn || TopLevel.GetTopLevel(this) is not { } top || !IsEffectivelyVisible) {
            _animating = false;
            _animStart = null;
            _bloom = _bloomTarget;
            InvalidateVisual();
            return;
        }
        _animStart ??= frameTime;
        var duration = _bloomTarget > _bloomStart ? BloomInDuration : BloomOutDuration;
        var elapsed = Math.Max(0.0, (frameTime - _animStart.Value).TotalSeconds);
        var t = Math.Clamp(elapsed / duration.TotalSeconds, 0.0, 1.0);
        // Smooth cubic-bezier-like quintic ease-out.
        var eased = 1.0 - Math.Pow(1.0 - t, 3.5);
        _bloom = _bloomStart + (_bloomTarget - _bloomStart) * eased;
        InvalidateVisual();
        if (t < 1.0) top.RequestAnimationFrame(StepBloom);
        else _animating = false;
    }

    public override void Render(DrawingContext context) {
        base.Render(context);
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;

        var dark = ActualThemeVariant == ThemeVariant.Dark;
        context.Custom(new BackdropDrawOp(new Rect(0, 0, w, h), dark, (float)Math.Clamp(_bloom, 0.0, 1.0)));
    }

    sealed record BackdropDrawOp(Rect Bounds, bool Dark, float Bloom) : ICustomDrawOperation {
        public void Dispose() { }
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => other is BackdropDrawOp op && Equals(op);

        public void Render(ImmediateDrawingContext context) {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
            using var lease = feature.Lease();
            if (lease.SkCanvas is not { } canvas) return;

            var w = (float)Bounds.Width;
            var h = (float)Bounds.Height;
            if (w <= 4f || h <= 4f) return;

            var outer = canvas.Save();
            canvas.ClipRect(new SKRect(0, 0, w, h));

            // 1. Quiet off-axis corner color fields (zero white in Dark mode so dark surfaces stay deep #262729).
            var cornerRadius = Math.Max(w, h) * 0.54f;
            var topLeftColor = Dark
                ? new SKColor(0x31, 0x5A, 0xA3, (byte)(14 + Math.Round(6 * Bloom)))
                : new SKColor(0x31, 0x5A, 0xA3, (byte)(15 + Math.Round(6 * Bloom)));
            var bottomRightColor = Dark
                ? new SKColor(0x64, 0x43, 0x97, (byte)(11 + Math.Round(5 * Bloom)))
                : new SKColor(0x6D, 0x1E, 0x40, (byte)(12 + Math.Round(5 * Bloom)));

            using (var tlShader = SKShader.CreateRadialGradient(
                new SKPoint(w * 0.08f, h * 0.10f), cornerRadius,
                [topLeftColor, SKColors.Transparent], null, SKShaderTileMode.Clamp))
            using (var tlPaint = new SKPaint { Shader = tlShader, IsAntialias = true })
                canvas.DrawRect(new SKRect(0, 0, w, h), tlPaint);

            using (var brShader = SKShader.CreateRadialGradient(
                new SKPoint(w * 0.92f, h * 0.90f), cornerRadius * 0.92f,
                [bottomRightColor, SKColors.Transparent], null, SKShaderTileMode.Clamp))
            using (var brPaint = new SKPaint { Shader = brShader, IsAntialias = true })
                canvas.DrawRect(new SKRect(0, 0, w, h), brPaint);

            // 2. Architectural 20-DIP micro-dot matrix around the Goal Card with focus bloom.
            const float spacing = 20f;
            var cx = w * 0.5f;
            var cy = h * 0.43f;
            var rx = Math.Max(220f, Math.Min(w * 0.46f, 440f)) * (1f + 0.12f * Bloom);
            var ry = Math.Max(160f, Math.Min(h * 0.42f, 300f)) * (1f + 0.12f * Bloom);

            var baseInk = Dark ? new SKColor(0xE2, 0xE2, 0xE0) : new SKColor(0x17, 0x13, 0x20);
            var accentInk = Dark ? new SKColor(0x86, 0xB9, 0xF0) : new SKColor(0x31, 0x5A, 0xA3);
            var basePeakAlpha = Dark ? 16f : 15f;
            var bloomBoostAlpha = Dark ? 15f : 16f;

            var startX = cx - MathF.Floor((cx - 12f) / spacing) * spacing;
            var startY = cy - MathF.Floor((cy - 12f) / spacing) * spacing;

            using var dotPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
            for (var y = startY; y < h - 8f; y += spacing) {
                var ny = (y - cy) / ry;
                if (MathF.Abs(ny) >= 1f) continue;
                for (var x = startX; x < w - 8f; x += spacing) {
                    var nx = (x - cx) / rx;
                    var distSq = nx * nx + ny * ny;
                    if (distSq >= 1f) continue;

                    var dist = MathF.Sqrt(distSq);
                    var falloff = 1f - dist;
                    falloff *= falloff * (3f - 2f * falloff); // smoothstep

                    // Subtle halo ring around the Goal Card perimeter when focused.
                    var ring = Bloom > 0.001f
                        ? Bloom * MathF.Exp(-MathF.Pow((dist - 0.48f) / 0.24f, 2f))
                        : 0f;

                    var alpha = Math.Clamp(basePeakAlpha * falloff + bloomBoostAlpha * ring, 0f, 38f);
                    if (alpha < 1.5f) continue;

                    var mix = Math.Clamp(ring * 0.85f, 0f, 1f);
                    var r = (byte)Math.Round(baseInk.Red + (accentInk.Red - baseInk.Red) * mix);
                    var g = (byte)Math.Round(baseInk.Green + (accentInk.Green - baseInk.Green) * mix);
                    var b = (byte)Math.Round(baseInk.Blue + (accentInk.Blue - baseInk.Blue) * mix);
                    dotPaint.Color = new SKColor(r, g, b, (byte)Math.Round(alpha));

                    var radius = 1.1f + 0.35f * ring;
                    canvas.DrawCircle(x, y, radius, dotPaint);
                }
            }

            canvas.RestoreToCount(outer);
        }
    }
}
