using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Capacitor.App.Services;

namespace Capacitor.App.Views.Onboarding;

/// Decorative session-stream illustration on the welcome step: three coding-agent streams with turn
/// ticks draw once into the kcap hub and settle calmly. Renders settled immediately under Reduce Motion.
public sealed class OnboardingStreamBanner : Control {
    const double TotalDurationSeconds = 3.85;
    const double HubSize = 42;
    const double BadgeRadius = 10.5;
    const double BranchBadgeRadius = 7.5;

    static readonly StreamSpec[] MainSpecs = [
        new("claude", Launch: 0.15, Duration: 1.90, ColorResource: "KcapClaudeBrandBrush", ForkFraction: 0.24, BranchVendor: "gemini", BranchUp: true),
        new("codex",  Launch: 0.75, Duration: 1.80, ColorResource: "KcapInfoBrush", ForkFraction: null, BranchVendor: null, BranchUp: false),
        new("cursor", Launch: 1.35, Duration: 1.95, ColorResource: "KcapPurpleBrush", ForkFraction: 0.30, BranchVendor: "copilot", BranchUp: false),
    ];

    static readonly Uri KcapIconUri = new("avares://kcap-desktop/Assets/kcap-icon.png");
    static readonly Lazy<Bitmap?> SharedKcapIcon = new(LoadKcapIcon);

    readonly Dictionary<string, Geometry> _vendorGlyphs = new(StringComparer.OrdinalIgnoreCase);

    ThemePalette? _palette;
    double _elapsed;
    double _resumeOffset;
    TimeSpan? _startFrame;
    int _generation;
    bool _snapped;

    public OnboardingStreamBanner() {
        Height = 124;
        IsHitTestVisible = false;
        Focusable = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);

        foreach (var vendor in new[] { "claude", "codex", "cursor", "gemini", "copilot" }) {
            if (VendorIcons.For(vendor) is { } glyph) _vendorGlyphs[vendor] = glyph;
        }

        ActualThemeVariantChanged += (_, _) => {
            _palette = null;
            InvalidateVisual();
        };
    }

    static Bitmap? LoadKcapIcon() {
        try {
            using var stream = AssetLoader.Open(KcapIconUri);
            return new Bitmap(stream);
        } catch {
            return null;
        }
    }

    internal void SnapToEnd() {
        _snapped = true;
        _generation++;
        _elapsed = TotalDurationSeconds;
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        _palette = null;
        ReducedMotion.Changed += OnReducedMotionChanged;
        StartOrSettle();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        ReducedMotion.Changed -= OnReducedMotionChanged;
        _generation++;
        _resumeOffset = _elapsed;
        base.OnDetachedFromVisualTree(e);
    }

    void OnReducedMotionChanged() {
        if (!ReducedMotion.IsOn) return;
        _generation++;
        _elapsed = TotalDurationSeconds;
        InvalidateVisual();
    }

    void StartOrSettle() {
        if (_snapped || ReducedMotion.IsOn || _elapsed >= TotalDurationSeconds) {
            _elapsed = TotalDurationSeconds;
            InvalidateVisual();
            return;
        }

        var gen = ++_generation;
        _resumeOffset = _elapsed;
        _startFrame = null;
        if (TopLevel.GetTopLevel(this) is { } top) {
            top.RequestAnimationFrame(ft => OnAnimationFrame(ft, gen));
        }
    }

    void OnAnimationFrame(TimeSpan frameTime, int generation) {
        if (generation != _generation) return;
        if (_snapped || ReducedMotion.IsOn) {
            _elapsed = TotalDurationSeconds;
            InvalidateVisual();
            return;
        }

        _startFrame ??= frameTime;
        _elapsed = Math.Clamp(_resumeOffset + (frameTime - _startFrame.Value).TotalSeconds, 0, TotalDurationSeconds);
        InvalidateVisual();

        if (_elapsed < TotalDurationSeconds && TopLevel.GetTopLevel(this) is { } top) {
            top.RequestAnimationFrame(ft => OnAnimationFrame(ft, generation));
        }
    }

    ThemePalette ResolvePalette() {
        if (_palette is { } cached) return cached;

        var dark = ActualThemeVariant == ThemeVariant.Dark;
        var border = ResourceColor("KcapBorderBrush", dark ? Color.Parse("#363739") : Color.Parse("#E3DFE8"));
        var muted = ResourceColor("KcapMutedBrush", dark ? Color.Parse("#C2C3C2") : Color.Parse("#4F495C"));
        var card = ResourceColor("KcapCardBrush", dark ? Color.Parse("#292A2E") : Color.Parse("#FBFAFC"));
        var text = ResourceColor("KcapTextBrush", dark ? Color.Parse("#E2E2E0") : Color.Parse("#171320"));
        var primary = ResourceColor("KcapPrimaryBrush", dark ? Color.Parse("#D6D6D1") : Color.Parse("#6D1E40"));

        var trackColor = Color.FromArgb(dark ? (byte)0x55 : (byte)0x90, border.R, border.G, border.B);
        var filamentColor = dark ? Color.FromArgb(0x96, 0xDE, 0xD9, 0xFF) : Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF);
        var hubRimColor = Color.FromArgb(dark ? (byte)0x55 : (byte)0x66, border.R, border.G, border.B);

        var streamColors = new Color[MainSpecs.Length];
        var streamPens = new Pen[MainSpecs.Length];
        var branchPens = new Pen[MainSpecs.Length];
        var badgeRimPens = new Pen[MainSpecs.Length];
        var tipBrushes = new SolidColorBrush[MainSpecs.Length];
        var glowBrushes = new SolidColorBrush[MainSpecs.Length];

        for (var i = 0; i < MainSpecs.Length; i++) {
            var accent = ResourceColor(MainSpecs[i].ColorResource, primary);
            streamColors[i] = accent;
            var brush = new SolidColorBrush(accent);
            streamPens[i] = new Pen(brush, 4.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            branchPens[i] = new Pen(brush, 2.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            badgeRimPens[i] = new Pen(brush, 1.5);
            tipBrushes[i] = brush;
            glowBrushes[i] = new SolidColorBrush(Color.FromArgb(0x44, accent.R, accent.G, accent.B));
        }

        return _palette = new ThemePalette(
            TrackPen: new Pen(new SolidColorBrush(trackColor), 4.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round),
            BranchTrackPen: new Pen(new SolidColorBrush(trackColor), 2.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round),
            FilamentPen: new Pen(new SolidColorBrush(filamentColor), 1.0, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round),
            BranchFilamentPen: new Pen(new SolidColorBrush(filamentColor), 0.7, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round),
            TickColor: muted,
            BadgeBrush: new SolidColorBrush(card),
            IconBrush: new SolidColorBrush(text),
            HubRimPen: new Pen(new SolidColorBrush(hubRimColor), 1.0),
            PrimaryColor: primary,
            StreamColors: streamColors,
            StreamPens: streamPens,
            BranchPens: branchPens,
            BadgeRimPens: badgeRimPens,
            TipBrushes: tipBrushes,
            GlowBrushes: glowBrushes);
    }

    Color ResourceColor(string key, Color fallback) {
        if (this.TryFindResource(key, ActualThemeVariant, out var value)) {
            if (value is ISolidColorBrush brush) return brush.Color;
            if (value is Color color) return color;
        }
        return fallback;
    }

    public override void Render(DrawingContext context) {
        base.Render(context);
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 160 || h < 48) return;

        var p = ResolvePalette();
        var midY = h / 2.0;
        var startX = BadgeRadius + 1.5;
        var hubCenterX = w - HubSize / 2.0 - 1.0;
        var hubLeft = hubCenterX - HubSize / 2.0;
        var railStart = startX + BadgeRadius + 2.0;
        var span = Math.Max(60.0, hubLeft - railStart);

        double[] startYs = [midY - 34.0, midY, midY + 34.0];
        double[] hubYs = [midY - 12.0, midY, midY + 12.0];
        double[] bendFractions = [0.58, 0.50, 0.66];

        for (var i = 0; i < MainSpecs.Length; i++) {
            var spec = MainSpecs[i];
            var y0 = startYs[i];
            var y1 = hubYs[i];
            var pts = i == 1
                ? new[] { new Point(railStart, y0), new Point(hubLeft, y1) }
                : new[] {
                    new Point(railStart, y0),
                    new Point(railStart + span * bendFractions[i], y0),
                    new Point(railStart + span * bendFractions[i], y1),
                    new Point(hubLeft, y1),
                };

            var polyline = BuildRoundedPolyline(pts, cornerRadius: 11.0);
            var rawT = Math.Clamp((_elapsed - spec.Launch) / spec.Duration, 0.0, 1.0);
            var eased = EaseOutQuad(rawT);

            DrawPolyline(context, polyline, 1.0, p.TrackPen);
            DrawCommitTicks(context, polyline, eased, p.TickColor, halfLength: 4.5, strokeWidth: 1.8, step: 38.0);

            if (eased > 0.001) {
                DrawPolyline(context, polyline, eased, p.StreamPens[i]);
                DrawPolyline(context, polyline, eased, p.FilamentPen);

                if (eased < 0.995) {
                    var tip = SamplePoint(polyline, eased * polyline.TotalLength);
                    context.DrawEllipse(p.GlowBrushes[i], null, tip, 7.0, 7.0);
                    context.DrawEllipse(p.TipBrushes[i], null, tip, 3.6, 3.6);
                }
            }

            if (spec.ForkFraction is { } forkF && spec.BranchVendor is { } branchVendor) {
                var forkX = railStart + span * forkF;
                var branchEndX = railStart + span * (forkF + 0.22);
                var branchY = spec.BranchUp ? Math.Max(12.0, y0 - 16.0) : Math.Min(h - 12.0, y0 + 16.0);
                var branchPts = new[] {
                    new Point(forkX, y0),
                    new Point(forkX + 12.0, y0),
                    new Point(forkX + 26.0, branchY),
                    new Point(branchEndX, branchY),
                };
                var branchPoly = BuildRoundedPolyline(branchPts, cornerRadius: 6.0);
                var branchLaunch = spec.Launch + spec.Duration * (forkF * 0.78);
                var branchT = EaseOutQuad(Math.Clamp((_elapsed - branchLaunch) / 1.15, 0.0, 1.0));

                DrawPolyline(context, branchPoly, 1.0, p.BranchTrackPen);
                DrawCommitTicks(context, branchPoly, branchT, p.TickColor, halfLength: 3.0, strokeWidth: 1.3, step: 26.0);

                if (branchT > 0.001) {
                    DrawPolyline(context, branchPoly, branchT, p.BranchPens[i]);
                    DrawPolyline(context, branchPoly, branchT, p.BranchFilamentPen);
                }

                if (eased >= forkF) {
                    context.DrawEllipse(p.BadgeBrush, p.BadgeRimPens[i], new Point(forkX, y0), 3.0, 3.0);
                }

                var tipOpacity = Math.Clamp(branchT * 1.4, 0.25, 1.0);
                using (context.PushOpacity(tipOpacity)) {
                    DrawVendorBadge(context, new Point(branchEndX + BranchBadgeRadius - 1, branchY), BranchBadgeRadius, branchVendor, p.BadgeRimPens[i], p.BadgeBrush, p.IconBrush);
                }
            }

            DrawVendorBadge(context, new Point(startX, y0), BadgeRadius, spec.Vendor, p.BadgeRimPens[i], p.BadgeBrush, p.IconBrush);
        }

        var hubRect = new Rect(hubCenterX - HubSize / 2.0, midY - HubSize / 2.0, HubSize, HubSize);
        var arrivalWindow = Math.Clamp((_elapsed - 2.65) / 1.10, 0.0, 1.0);
        if (arrivalWindow > 0.0 && arrivalWindow < 1.0 && !ReducedMotion.IsOn && !_snapped) {
            var ringScale = 1.0 + 0.34 * EaseOutQuad(arrivalWindow);
            var ringAlpha = (byte)(Math.Clamp((1.0 - arrivalWindow) * 0.42, 0.0, 1.0) * 255);
            var ringColor = Color.FromArgb(ringAlpha, p.PrimaryColor.R, p.PrimaryColor.G, p.PrimaryColor.B);
            var expand = HubSize * (ringScale - 1.0) / 2.0;
            context.DrawRectangle(null, new Pen(new SolidColorBrush(ringColor), 1.5),
                new RoundedRect(hubRect.Inflate(expand), 9.0 + expand * 0.5));
        }

        var clip = new RoundedRect(hubRect, 9.0);
        if (SharedKcapIcon.Value is { } icon) {
            using (context.PushClip(clip)) {
                context.DrawImage(icon, hubRect);
            }
            context.DrawRectangle(null, p.HubRimPen, clip);
        } else {
            context.DrawRectangle(new SolidColorBrush(p.PrimaryColor), p.HubRimPen, clip);
        }
    }

    void DrawVendorBadge(DrawingContext context, Point center, double radius, string vendor, IPen rimPen, IBrush fill, IBrush ink) {
        context.DrawEllipse(fill, rimPen, center, radius, radius);
        if (!_vendorGlyphs.TryGetValue(vendor, out var glyph)) return;

        var glyphSize = radius * 1.15;
        var scale = glyphSize / 24.0;
        var tx = center.X - glyphSize / 2.0;
        var ty = center.Y - glyphSize / 2.0;
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(tx, ty))) {
            context.DrawGeometry(ink, null, glyph);
        }
    }

    static void DrawCommitTicks(DrawingContext context, PolylineData poly, double progress, Color tickColor, double halfLength, double strokeWidth, double step) {
        var reached = progress * poly.TotalLength;
        var index = 0;
        for (var d = step * 0.8; d < poly.TotalLength - 18.0; d += step + (index % 3) * 5.0) {
            index++;
            var reveal = Math.Clamp((reached - d) / 14.0, 0.0, 1.0);
            if (reveal <= 0.01) continue;

            var pt = SamplePoint(poly, d);
            var a = SamplePoint(poly, Math.Max(0, d - 1.5));
            var b = SamplePoint(poly, Math.Min(poly.TotalLength, d + 1.5));
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var len = double.Hypot(dx, dy);
            if (len < 0.001) continue;
            var nx = -dy / len;
            var ny = dx / len;

            var alpha = (byte)(reveal * 0.38 * 255);
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(alpha, tickColor.R, tickColor.G, tickColor.B)), strokeWidth, lineCap: PenLineCap.Round);
            context.DrawLine(pen, new Point(pt.X - nx * halfLength, pt.Y - ny * halfLength), new Point(pt.X + nx * halfLength, pt.Y + ny * halfLength));
        }
    }

    static void DrawPolyline(DrawingContext context, PolylineData poly, double fraction, IPen pen) {
        if (poly.Points.Length < 2 || fraction <= 0) return;
        var target = Math.Clamp(fraction, 0.0, 1.0) * poly.TotalLength;
        var geometry = new StreamGeometry();
        using (var gc = geometry.Open()) {
            gc.BeginFigure(poly.Points[0], isFilled: false);
            var acc = 0.0;
            for (var i = 1; i < poly.Points.Length; i++) {
                var segLen = poly.SegmentLengths[i - 1];
                if (acc + segLen <= target) {
                    gc.LineTo(poly.Points[i]);
                    acc += segLen;
                } else {
                    var rem = target - acc;
                    var t = segLen > 0.0001 ? rem / segLen : 0.0;
                    var prev = poly.Points[i - 1];
                    var curr = poly.Points[i];
                    gc.LineTo(new Point(prev.X + (curr.X - prev.X) * t, prev.Y + (curr.Y - prev.Y) * t));
                    break;
                }
            }
            gc.EndFigure(isClosed: false);
        }
        context.DrawGeometry(null, pen, geometry);
    }

    static Point SamplePoint(PolylineData poly, double distance) {
        if (distance <= 0 || poly.Points.Length < 2) return poly.Points[0];
        var acc = 0.0;
        for (var i = 1; i < poly.Points.Length; i++) {
            var segLen = poly.SegmentLengths[i - 1];
            if (acc + segLen >= distance || i == poly.Points.Length - 1) {
                var t = segLen > 0.0001 ? Math.Clamp((distance - acc) / segLen, 0.0, 1.0) : 0.0;
                var prev = poly.Points[i - 1];
                var curr = poly.Points[i];
                return new Point(prev.X + (curr.X - prev.X) * t, prev.Y + (curr.Y - prev.Y) * t);
            }
            acc += segLen;
        }
        return poly.Points[^1];
    }

    static PolylineData BuildRoundedPolyline(Point[] corners, double cornerRadius) {
        var result = new List<Point>(corners.Length * 6) { corners[0] };
        for (var i = 1; i < corners.Length - 1; i++) {
            var prev = corners[i - 1];
            var curr = corners[i];
            var next = corners[i + 1];
            var dBefore = double.Hypot(curr.X - prev.X, curr.Y - prev.Y);
            var dAfter = double.Hypot(next.X - curr.X, next.Y - curr.Y);
            var trim = Math.Min(cornerRadius, Math.Min(dBefore, dAfter) * 0.45);
            if (trim < 0.5) {
                result.Add(curr);
                continue;
            }

            var p0 = new Point(curr.X - (curr.X - prev.X) / dBefore * trim, curr.Y - (curr.Y - prev.Y) / dBefore * trim);
            var p2 = new Point(curr.X + (next.X - curr.X) / dAfter * trim, curr.Y + (next.Y - curr.Y) / dAfter * trim);
            result.Add(p0);
            const int arcSteps = 6;
            for (var s = 1; s <= arcSteps; s++) {
                var t = s / (double)arcSteps;
                var inv = 1.0 - t;
                var x = inv * inv * p0.X + 2 * inv * t * curr.X + t * t * p2.X;
                var y = inv * inv * p0.Y + 2 * inv * t * curr.Y + t * t * p2.Y;
                result.Add(new Point(x, y));
            }
        }
        result.Add(corners[^1]);

        var points = result.ToArray();
        var segs = new double[points.Length - 1];
        var total = 0.0;
        for (var i = 1; i < points.Length; i++) {
            segs[i - 1] = double.Hypot(points[i].X - points[i - 1].X, points[i].Y - points[i - 1].Y);
            total += segs[i - 1];
        }
        return new PolylineData(points, segs, total);
    }

    static double EaseOutQuad(double t) => 1.0 - (1.0 - t) * (1.0 - t);

    readonly record struct StreamSpec(
        string Vendor,
        double Launch,
        double Duration,
        string ColorResource,
        double? ForkFraction,
        string? BranchVendor,
        bool BranchUp);

    readonly record struct PolylineData(Point[] Points, double[] SegmentLengths, double TotalLength);

    sealed record ThemePalette(
        Pen TrackPen,
        Pen BranchTrackPen,
        Pen FilamentPen,
        Pen BranchFilamentPen,
        Color TickColor,
        SolidColorBrush BadgeBrush,
        SolidColorBrush IconBrush,
        Pen HubRimPen,
        Color PrimaryColor,
        Color[] StreamColors,
        Pen[] StreamPens,
        Pen[] BranchPens,
        Pen[] BadgeRimPens,
        SolidColorBrush[] TipBrushes,
        SolidColorBrush[] GlowBrushes);
}
