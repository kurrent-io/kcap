using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Capacitor.App.Views;

/// Applies a feathered vertical alpha mask to a <see cref="ScrollViewer"/> (or an <see cref="ItemsControl"/>'s
/// inner <see cref="ScrollViewer"/>) only at edges that currently have scrolled content beyond them,
/// avoiding hard text cuts while keeping resting top and bottom items completely crisp.
public static class ScrollEdgeFade {
    const double RampPixels = 16.0;

    public static readonly AttachedProperty<double> FadeLengthProperty =
        AvaloniaProperty.RegisterAttached<Control, double>("FadeLength", typeof(ScrollEdgeFade));

    static readonly AttachedProperty<Host?> HostProperty =
        AvaloniaProperty.RegisterAttached<Control, Host?>("Host", typeof(ScrollEdgeFade));

    static ScrollEdgeFade() {
        FadeLengthProperty.Changed.AddClassHandler<Control>((control, e) => {
            var length = e.NewValue is double d ? d : 0.0;
            if (length > 0.0) {
                if (control.GetValue(HostProperty) is { } existing) {
                    existing.SetFadeLength(length);
                } else {
                    control.SetValue(HostProperty, new Host(control, length));
                }
            } else if (control.GetValue(HostProperty) is { } host) {
                host.Detach();
                control.SetValue(HostProperty, null);
            }
        });
    }

    public static double GetFadeLength(Control element) => element.GetValue(FadeLengthProperty);
    public static void SetFadeLength(Control element, double value) => element.SetValue(FadeLengthProperty, value);

    sealed class Host {
        readonly Control _owner;
        ScrollViewer? _scroller;
        double _fadeLength;
        int _lastTopKey = -1;
        int _lastBottomKey = -1;
        bool _detached;

        public Host(Control owner, double fadeLength) {
            _owner = owner;
            _fadeLength = fadeLength;
            owner.AttachedToVisualTree += OnOwnerAttached;
            owner.DetachedFromVisualTree += OnOwnerDetached;
            if (owner is TemplatedControl tc)
                tc.TemplateApplied += OnTemplateApplied;

            TryBindScroller();
        }

        public void SetFadeLength(double fadeLength) {
            _fadeLength = fadeLength;
            InvalidateCache();
            UpdateMask();
        }

        void OnOwnerAttached(object? sender, VisualTreeAttachmentEventArgs e) => TryBindScroller();

        void OnOwnerDetached(object? sender, VisualTreeAttachmentEventArgs e) => ClearMask();

        void OnTemplateApplied(object? sender, TemplateAppliedEventArgs e) => TryBindScroller();

        void TryBindScroller() {
            if (_detached) return;
            var candidate = _owner as ScrollViewer ?? _owner.FindDescendantOfType<ScrollViewer>();
            if (ReferenceEquals(candidate, _scroller)) {
                UpdateMask();
                return;
            }

            UnbindScroller();
            _scroller = candidate;
            if (_scroller is not null) {
                _scroller.ScrollChanged += OnScrollChanged;
                _scroller.PropertyChanged += OnScrollerPropertyChanged;
                UpdateMask();
            }
        }

        void UnbindScroller() {
            if (_scroller is null) return;
            _scroller.ScrollChanged -= OnScrollChanged;
            _scroller.PropertyChanged -= OnScrollerPropertyChanged;
            ClearMask();
            _scroller = null;
        }

        void OnScrollChanged(object? sender, ScrollChangedEventArgs e) => UpdateMask();

        void OnScrollerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e) {
            if (e.Property == Visual.BoundsProperty
                || e.Property == ScrollViewer.OffsetProperty
                || e.Property == ScrollViewer.ExtentProperty
                || e.Property == ScrollViewer.ViewportProperty) {
                UpdateMask();
            }
        }

        void UpdateMask() {
            if (_detached || _scroller is not { } sv) return;

            var height = sv.Bounds.Height;
            var viewportH = sv.Viewport.Height > 0 ? sv.Viewport.Height : height;
            var extentH = sv.Extent.Height;
            if (_fadeLength <= 0.0
                || height <= _fadeLength * 2.2
                || extentH <= viewportH + 1.0) {
                ClearMask();
                return;
            }

            var topStrength = Math.Clamp(sv.Offset.Y / RampPixels, 0.0, 1.0);
            var remaining = extentH - viewportH - sv.Offset.Y;
            var bottomStrength = Math.Clamp(remaining / RampPixels, 0.0, 1.0);

            if (topStrength <= 0.01 && bottomStrength <= 0.01) {
                ClearMask();
                return;
            }

            var topFraction = Math.Clamp((_fadeLength * topStrength) / height, 0.0, 0.35);
            var bottomFraction = Math.Clamp((_fadeLength * bottomStrength) / height, 0.0, 0.35);

            // Quantize to 1/400th of viewport height so mid-scroll frames allocate zero brushes.
            var topKey = (int)Math.Round(topFraction * 400.0);
            var bottomKey = (int)Math.Round(bottomFraction * 400.0);
            if (topKey == _lastTopKey && bottomKey == _lastBottomKey)
                return;

            _lastTopKey = topKey;
            _lastBottomKey = bottomKey;

            var tStop = topKey / 400.0;
            var bStop = bottomKey / 400.0;

            var stops = new GradientStops();
            if (tStop > 0.002) {
                stops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.0));
                stops.Add(new GradientStop(Color.FromArgb(148, 0, 0, 0), tStop * 0.48));
                stops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), tStop));
            } else {
                stops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.0));
            }

            if (bStop > 0.002) {
                var bStart = 1.0 - bStop;
                stops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), bStart));
                stops.Add(new GradientStop(Color.FromArgb(148, 0, 0, 0), bStart + bStop * 0.52));
                stops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 1.0));
            } else {
                stops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), 1.0));
            }

            sv.OpacityMask = new LinearGradientBrush {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = stops,
            };
        }

        void InvalidateCache() {
            _lastTopKey = -1;
            _lastBottomKey = -1;
        }

        void ClearMask() {
            if (_lastTopKey == 0 && _lastBottomKey == 0 && _scroller?.OpacityMask is null)
                return;
            _lastTopKey = 0;
            _lastBottomKey = 0;
            if (_scroller is not null)
                _scroller.OpacityMask = null;
        }

        public void Detach() {
            if (_detached) return;
            _detached = true;
            _owner.AttachedToVisualTree -= OnOwnerAttached;
            _owner.DetachedFromVisualTree -= OnOwnerDetached;
            if (_owner is TemplatedControl tc)
                tc.TemplateApplied -= OnTemplateApplied;
            UnbindScroller();
        }
    }
}
