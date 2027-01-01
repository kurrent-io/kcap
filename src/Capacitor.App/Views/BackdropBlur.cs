using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Styling;
using Avalonia.Threading;
using SkiaSharp;

namespace Capacitor.App.Views;

/// The glass behind floating cards (a live Skia backdrop blur) and the fade behind borderless header and composer
/// bars. A bar is not blurred: text scrolls right under it and is repainted in strips, and a blur reads only the
/// strip being repainted, so each one comes out as a grey band with a hard seam.
/// Hidden in Classic mode and under higher contrast or reduced transparency via <c>Design/Modern.axaml</c>.
public sealed class BackdropBlur : Control {
    const float CardSigma = 20f;

    static readonly (double Offset, byte Alpha)[] TopEdgeFade = [(0, 255), (0.54, 242), (0.75, 152), (0.90, 44), (1, 0)];
    static readonly (double Offset, byte Alpha)[] BottomEdgeFade = [(0, 248), (0.48, 220), (0.72, 132), (0.90, 38), (1, 0)];

    public static readonly StyledProperty<BackdropBlurKind> KindProperty =
        AvaloniaProperty.Register<BackdropBlur, BackdropBlurKind>(nameof(Kind));

    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty =
        AvaloniaProperty.Register<BackdropBlur, CornerRadius>(nameof(CornerRadius));

    const string WorkspaceBrushKey = "KcapReadingPaneBrush";

    public static readonly StyledProperty<double> TintOpacityProperty =
        AvaloniaProperty.Register<BackdropBlur, double>(nameof(TintOpacity), 0.68);

    public static readonly StyledProperty<bool> UseCanvasInDarkProperty =
        AvaloniaProperty.Register<BackdropBlur, bool>(nameof(UseCanvasInDark));

    static readonly HashSet<BackdropBlur> Attached = [];
    static int _softwareNoted;

    static BackdropBlur() =>
        AffectsRender<BackdropBlur>(KindProperty, CornerRadiusProperty, TintOpacityProperty, UseCanvasInDarkProperty);

    public BackdropBlur() {
        IsHitTestVisible = false;
        Focusable = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        ResourcesChanged += (_, _) => InvalidateVisual();
    }

    public BackdropBlurKind Kind {
        get => GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public CornerRadius CornerRadius {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public double TintOpacity {
        get => GetValue(TintOpacityProperty);
        set => SetValue(TintOpacityProperty, value);
    }

    public bool UseCanvasInDark {
        get => GetValue(UseCanvasInDarkProperty);
        set => SetValue(UseCanvasInDarkProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        Attached.Add(this);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        Attached.Remove(this);
        base.OnDetachedFromVisualTree(e);
    }

    /// Repaints in full all glass that repainting <paramref name="changed"/> would repaint a patch of. The blur reads
    /// only what is repainted, so a patch blurred on its own shows as a box against the glass around it. Call it
    /// once, in the same UI turn as the changes: a frame later, the box would flash instead. Returns the glass it
    /// repaints, which is part of the same frame's change.
    internal static IReadOnlyList<Visual> RepaintGlassAround(IEnumerable<Visual> changed) {
        if (Attached.Count == 0) return [];
        var repainted = new List<Visual>();
        foreach (var window in changed.GroupBy(TopLevel.GetTopLevel)) {
            if (window.Key is { } root) RepaintGlassAround(root, window, repainted);
        }
        return repainted;
    }

    // Avalonia repaints one rectangle around everything that changed in a window, so glass is patched by lying
    // anywhere in it, touching a changed visual or not, and each glass added can widen it.
    static void RepaintGlassAround(TopLevel root, IEnumerable<Visual> changed, List<Visual> glassRepainted) {
        var window = new Rect(root.Bounds.Size);
        Rect? repainted = null;
        foreach (var visual in changed) {
            if (AreaIn(root, visual) is { } area && area.Intersects(window)) repainted = repainted?.Union(area) ?? area;
        }
        if (repainted is not { } bounds) return;

        var padding = 2 / root.RenderScaling;
        var waiting = Attached.Where(glass => glass.Kind == BackdropBlurKind.Card && glass.IsEffectivelyVisible && ReferenceEquals(TopLevel.GetTopLevel(glass), root)).ToList();
        for (var i = 0; i < waiting.Count; i++) {
            // The rectangle is padded by a device pixel and rounded out to whole ones, whatever the window's scale.
            if (AreaIn(root, waiting[i]) is not { } area || !bounds.Inflate(padding).Intersects(area)) continue;
            waiting[i].InvalidateVisual();
            glassRepainted.Add(waiting[i]);
            waiting.RemoveAt(i);
            bounds = bounds.Union(area);
            i = -1;
        }
    }

    static Rect? AreaIn(TopLevel root, Visual visual) =>
        visual.TransformToVisual(root) is { } toRoot ? new Rect(visual.Bounds.Size).TransformToAABB(toRoot) : null;

    public override void Render(DrawingContext context) {
        base.Render(context);
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;

        var dark = ActualThemeVariant == ThemeVariant.Dark;
        var kind = Kind;
        // Every header and composer edge sits on a Modern workspace island, so it tints with that island's own colour.
        // Theme-dictionary entries resolve only for a named variant, hence ActualThemeVariant.
        var sourceKey = kind != BackdropBlurKind.Card && !(dark && UseCanvasInDark)
                && this.TryFindResource(WorkspaceBrushKey, ActualThemeVariant, out _)
            ? WorkspaceBrushKey
            : dark
                ? (UseCanvasInDark ? "KcapCanvasBrush" : "KcapSurfaceBrush")
                : (kind == BackdropBlurKind.Card ? "KcapSurfaceBrush" : "KcapCanvasBrush");
        var baseColor = this.TryFindResource(sourceKey, ActualThemeVariant, out var found) && found is ISolidColorBrush brush
            ? brush.Color
            : dark ? Color.FromRgb(0x20, 0x21, 0x23) : Colors.White;
        if (dark && UseCanvasInDark && kind == BackdropBlurKind.Card) {
            context.FillRectangle(new ImmutableSolidColorBrush(baseColor), new Rect(0, 0, w, h), (float)CornerRadius.TopLeft);
            return;
        }
        if (kind != BackdropBlurKind.Card) {
            context.FillRectangle(EdgeFade(baseColor, top: kind == BackdropBlurKind.TopEdge), new Rect(0, 0, w, h));
            return;
        }
        var effectiveOpacity = dark ? Math.Max(TintOpacity, 0.86) : TintOpacity;
        var alpha = (byte)Math.Clamp(Math.Round(effectiveOpacity * 255.0), 0, 255);
        var tint = Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B);

        context.Custom(new BlurDrawOperation(new Rect(0, 0, w, h), CornerRadius, tint, dark));
    }

    static ImmutableLinearGradientBrush EdgeFade(Color color, bool top) => new(
        (top ? TopEdgeFade : BottomEdgeFade)
            .Select(stop => new ImmutableGradientStop(stop.Offset, Color.FromArgb(stop.Alpha, color.R, color.G, color.B))).ToList(),
        startPoint: new RelativePoint(0, top ? 0 : 1, RelativeUnit.Relative),
        endPoint: new RelativePoint(0, top ? 1 : 0, RelativeUnit.Relative));

    /// The blur reads only what lies inside this control and the current clip, clamping at that edge. Beyond its
    /// bounds sit the island rim and the desk, which a wide kernel smears in as a grey haze; outside a partial
    /// redraw's dirty rect sit the previous frame's pixels, its own text included. Use DeviceClipBounds rather
    /// than LocalClipBounds: SkCanvas::getLocalClipBounds outsets by 1 device pixel for culling, which reaches
    /// into an un-repainted 1-DIP border or adjacent glyph and clamps it across the whole kernel.
    static bool TryBlurSource(SKCanvas canvas, SKRect skRect, out SKRect source) {
        source = skRect;
        if (!canvas.GetDeviceClipBounds(out var devClip) || devClip.IsEmpty) return false;
        if (!canvas.TotalMatrix.TryInvert(out var inverse)) return false;
        var eps = MathF.Min(0.01f, MathF.Min(devClip.Width, devClip.Height) * 0.25f);
        var localClip = inverse.MapRect(new SKRect(
            devClip.Left + eps, devClip.Top + eps, devClip.Right - eps, devClip.Bottom - eps));
        if (!source.IntersectsWith(localClip)) return false;
        source.Intersect(localClip);
        return true;
    }

    internal static void RenderCard(SKCanvas canvas, SKRect skRect, CornerRadius cornerRadius, SKColor skTint, bool dark, bool gpu) {
        var maxRadius = Math.Min(skRect.Width, skRect.Height) * 0.5f;
        float Clamp(double r) => (float)Math.Clamp(r, 0, maxRadius);
        using var clipRRect = new SKRoundRect();
        clipRRect.SetRectRadii(skRect, [
            new SKPoint(Clamp(cornerRadius.TopLeft), Clamp(cornerRadius.TopLeft)),
            new SKPoint(Clamp(cornerRadius.TopRight), Clamp(cornerRadius.TopRight)),
            new SKPoint(Clamp(cornerRadius.BottomRight), Clamp(cornerRadius.BottomRight)),
            new SKPoint(Clamp(cornerRadius.BottomLeft), Clamp(cornerRadius.BottomLeft)),
        ]);

        if (!gpu) {
            var fastTint = skTint.WithAlpha(Math.Max(skTint.Alpha, (byte)236));
            using var fastPaint = new SKPaint();
            fastPaint.Color = fastTint;
            fastPaint.IsAntialias = true;
            canvas.DrawRoundRect(clipRRect, fastPaint);
            return;
        }

        if (!TryBlurSource(canvas, skRect, out var source)) return;
        using var filter = SKImageFilter.CreateBlur(CardSigma, CardSigma, SKShaderTileMode.Clamp, null, source);

        var outer = canvas.Save();
        canvas.ClipRoundRect(clipRRect, antialias: true);

        var rec = new SKCanvasSaveLayerRec {
            Bounds = skRect,
            Backdrop = filter,
        };
        var layer = canvas.SaveLayer(rec);
        using (var fillPaint = new SKPaint()) {
            fillPaint.Color = skTint;
            fillPaint.IsAntialias = true;
            canvas.DrawRect(skRect, fillPaint);
        }

        if (!dark) {
            using var sheenShader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0),
                new SKPoint(0, Math.Min(skRect.Height, 64f)),
                [new SKColor(255, 255, 255, 0x50), SKColors.Transparent],
                null,
                SKShaderTileMode.Clamp);
            using var sheenPaint = new SKPaint();
            sheenPaint.Shader = sheenShader;
            sheenPaint.IsAntialias = true;
            canvas.DrawRect(skRect, sheenPaint);
        }

        canvas.RestoreToCount(layer);
        canvas.RestoreToCount(outer);
    }

    sealed record BlurDrawOperation(Rect Bounds, CornerRadius CornerRadius, Color Tint, bool Dark)
            : ICustomDrawOperation {
        public void Dispose() { }

        public bool HitTest(Point p) => false;

        public bool Equals(ICustomDrawOperation? other) =>
            other is BlurDrawOperation op && Equals(op);

        public void Render(ImmediateDrawingContext context) {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) {
                var fallback = new ImmutableSolidColorBrush(Tint);
                context.FillRectangle(fallback, Bounds, (float)CornerRadius.TopLeft);
                return;
            }

            using var lease = feature.Lease();
            if (lease.SkCanvas is not { } canvas) return;

            var skRect = new SKRect(0, 0, (float)Bounds.Width, (float)Bounds.Height);
            if (skRect.Width <= 0 || skRect.Height <= 0) return;

            var skTint = new SKColor(Tint.R, Tint.G, Tint.B, Tint.A);
            // Offscreen snapshots (e.g. WorkspaceSwitchCover's RenderTargetBitmap) have no GPU GrContext;
            // skip expensive CPU Gaussian SaveLayer convolutions so session switching stays instantaneous.
            var gpu = lease.GrContext is not null;
            // Those stills are drawn on the UI thread; a window that paints without a GPU does so on the render thread.
            if (!gpu && !Dispatcher.UIThread.CheckAccess() && Interlocked.Exchange(ref _softwareNoted, 1) == 0)
                Dispatcher.UIThread.Post(DesktopModernChrome.NoteSoftwareRendering);
            RenderCard(canvas, skRect, CornerRadius, skTint, Dark, gpu);
        }
    }
}
