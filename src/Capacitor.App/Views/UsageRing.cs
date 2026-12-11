using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Capacitor.App.Services;

namespace Capacitor.App.Views;

/// A ring gauge filling clockwise from twelve o'clock, with an optional tick marking a peak. A
/// null <see cref="Value"/> is unknown, not zero, so the ring fills whole in whatever brush the
/// caller gives an unknown reading.
public sealed class UsageRing : Control {
    public static readonly StyledProperty<double?> ValueProperty =
        AvaloniaProperty.Register<UsageRing, double?>(nameof(Value));
    public static readonly StyledProperty<double?> PeakProperty =
        AvaloniaProperty.Register<UsageRing, double?>(nameof(Peak));
    public static readonly StyledProperty<double> ThicknessProperty =
        AvaloniaProperty.Register<UsageRing, double>(nameof(Thickness), 4);
    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<UsageRing, IBrush?>(nameof(TrackBrush));
    /// A translucent track keeps the same step from whatever is behind it, a hover fill included.
    public static readonly StyledProperty<double> TrackOpacityProperty =
        AvaloniaProperty.Register<UsageRing, double>(nameof(TrackOpacity), 1);
    public static readonly StyledProperty<IBrush?> FillBrushProperty =
        AvaloniaProperty.Register<UsageRing, IBrush?>(nameof(FillBrush));
    public static readonly StyledProperty<IBrush?> PeakBrushProperty =
        AvaloniaProperty.Register<UsageRing, IBrush?>(nameof(PeakBrush));

    /// The drawn fill, which eases toward <see cref="Value"/> unless motion is reduced.
    static readonly StyledProperty<double> SweepProperty =
        AvaloniaProperty.Register<UsageRing, double>("Sweep");

    static readonly Transitions SweepTransitions = [
        new DoubleTransition { Property = SweepProperty, Duration = TimeSpan.FromMilliseconds(420), Easing = new CubicEaseOut() },
    ];

    static UsageRing() {
        AffectsRender<UsageRing>(SweepProperty, PeakProperty, ThicknessProperty, TrackBrushProperty, TrackOpacityProperty, FillBrushProperty, PeakBrushProperty);
    }

    public double? Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double? Peak { get => GetValue(PeakProperty); set => SetValue(PeakProperty, value); }
    public double Thickness { get => GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }
    public IBrush? TrackBrush { get => GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public double TrackOpacity { get => GetValue(TrackOpacityProperty); set => SetValue(TrackOpacityProperty, value); }
    public IBrush? FillBrush { get => GetValue(FillBrushProperty); set => SetValue(FillBrushProperty, value); }
    public IBrush? PeakBrush { get => GetValue(PeakBrushProperty); set => SetValue(PeakBrushProperty, value); }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        ReducedMotion.Changed += OnMotionChanged;
        OnMotionChanged();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        ReducedMotion.Changed -= OnMotionChanged;
        base.OnDetachedFromVisualTree(e);
    }

    void OnMotionChanged() => Transitions = ReducedMotion.IsOn ? null : SweepTransitions;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty) SetValue(SweepProperty, Math.Clamp(Value ?? 1, 0, 1));
    }

    public override void Render(DrawingContext context) {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        var thickness = Thickness;
        if (size <= thickness * 2) return;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var radius = (size - thickness) / 2;

        if (TrackBrush is { } track)
            using (context.PushOpacity(TrackOpacity))
                context.DrawEllipse(null, new Pen(track, thickness), center, radius, radius);

        var sweep = Value is null ? 1 : GetValue(SweepProperty);
        if (FillBrush is { } fill && sweep > 0) {
            var pen = new Pen(fill, thickness, lineCap: PenLineCap.Round);
            if (sweep >= 0.999) context.DrawEllipse(null, pen, center, radius, radius);
            else {
                var geometry = new StreamGeometry();
                using (var g = geometry.Open()) {
                    g.BeginFigure(PointAt(center, radius, 0), false);
                    g.ArcTo(PointAt(center, radius, sweep), new Size(radius, radius), 0, sweep > 0.5, SweepDirection.Clockwise);
                    g.EndFigure(false);
                }
                context.DrawGeometry(null, pen, geometry);
            }
        }

        if (Peak is { } peak && PeakBrush is { } peakBrush) {
            var at = Math.Clamp(peak, 0, 1);
            var reach = thickness / 2 + 1.5;
            context.DrawLine(new Pen(peakBrush, Math.Max(1.5, thickness / 3), lineCap: PenLineCap.Round),
                PointAt(center, radius - reach, at), PointAt(center, radius + reach, at));
        }
    }

    static Point PointAt(Point center, double radius, double fraction) {
        var angle = fraction * 2 * Math.PI - Math.PI / 2;
        return new Point(center.X + radius * Math.Cos(angle), center.Y + radius * Math.Sin(angle));
    }
}
