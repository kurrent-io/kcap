using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Capacitor.App.Services;

namespace Capacitor.App.Views;

/// Attaches a sliding pill thumb behind <c>Border.kcapSegment</c> items in Modern mode so switching
/// tabs glides smoothly without layout-loop re-entrancy while updating active text immediately.
public static class SegmentPill {
    static readonly TimeSpan GlideDuration = TimeSpan.FromMilliseconds(170);

    public static readonly AttachedProperty<bool> EnabledProperty =
        AvaloniaProperty.RegisterAttached<Border, bool>("Enabled", typeof(SegmentPill));

    static readonly AttachedProperty<Host?> HostProperty =
        AvaloniaProperty.RegisterAttached<Border, Host?>("Host", typeof(SegmentPill));

    static SegmentPill() {
        EnabledProperty.Changed.AddClassHandler<Border>((border, e) => {
            if (e.NewValue is true) {
                if (border.GetValue(HostProperty) is null)
                    border.SetValue(HostProperty, new Host(border));
            } else if (border.GetValue(HostProperty) is { } host) {
                host.Detach();
                border.SetValue(HostProperty, null);
            }
        });
    }

    public static bool GetEnabled(Border element) => element.GetValue(EnabledProperty);
    public static void SetEnabled(Border element, bool value) => element.SetValue(EnabledProperty, value);

    sealed class Host {
        readonly Border _segment;
        readonly StackPanel? _items;
        readonly Panel _wrapper;
        readonly Border _thumb;
        readonly TranslateTransform _translate = new();
        double _currentX;
        double _currentWidth;
        double _fromX;
        double _fromWidth;
        double _lastTargetX = double.NaN;
        double _lastTargetWidth = double.NaN;
        TimeSpan? _animStart;
        bool _animating;
        bool _positioned;
        bool _detached;

        public Host(Border segment) {
            _segment = segment;
            _thumb = new Border {
                Classes = { "kcapSegmentThumb" },
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false,
                Opacity = 0,
                RenderTransform = _translate,
            };
            _wrapper = new Panel();

            if (segment.Child is StackPanel stack) {
                _items = stack;
                segment.Child = null;
                _wrapper.Children.Add(_thumb);
                _wrapper.Children.Add(stack);
                segment.Child = _wrapper;
                segment.Classes.Add("pillReady");
                HookChildren(stack);
                stack.Children.CollectionChanged += OnChildrenCollectionChanged;
                segment.LayoutUpdated += OnLayoutUpdated;
            }
        }

        void OnChildrenCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) {
            if (_items is not null) HookChildren(_items);
            Sync(allowAnimate: false);
        }

        void HookChildren(StackPanel stack) {
            foreach (var child in stack.Children) {
                if (child is not Button btn) continue;
                btn.Classes.CollectionChanged -= OnButtonClassesChanged;
                btn.Classes.CollectionChanged += OnButtonClassesChanged;
            }
        }

        void OnButtonClassesChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
            Dispatcher.UIThread.Post(() => Sync(allowAnimate: true), DispatcherPriority.Render);

        void OnLayoutUpdated(object? sender, EventArgs e) => Sync(allowAnimate: false);

        void Sync(bool allowAnimate) {
            if (_detached || _items is null) return;
            Button? active = null;
            foreach (var child in _items.Children) {
                if (child is Button { IsVisible: true } btn && btn.Classes.Contains("active")) {
                    active = btn;
                    break;
                }
            }

            if (active is null || active.Bounds.Width <= 0) {
                _animating = false;
                _animStart = null;
                _thumb.Opacity = 0;
                _positioned = false;
                _lastTargetX = double.NaN;
                _lastTargetWidth = double.NaN;
                return;
            }

            var outerRadius = _segment.CornerRadius.TopLeft;
            var innerRadius = outerRadius >= 100.0
                ? 999.0
                : Math.Max(4.0, outerRadius - _segment.Padding.Left);
            if (Math.Abs(_thumb.CornerRadius.TopLeft - innerRadius) > 0.1)
                _thumb.CornerRadius = new CornerRadius(innerRadius);

            var targetX = active.Bounds.X;
            var targetWidth = active.Bounds.Width;

            // Never restart or fight an in-flight glide when LayoutUpdated fires for the same target.
            if (_positioned
                && Math.Abs(_lastTargetX - targetX) < 0.5
                && Math.Abs(_lastTargetWidth - targetWidth) < 0.5) {
                return;
            }

            var top = TopLevel.GetTopLevel(_segment);
            var canAnimate = allowAnimate
                && _positioned
                && !ReducedMotion.IsOn
                && top?.Classes.Contains(DesktopModernChrome.MotionClass) == true;

            _lastTargetX = targetX;
            _lastTargetWidth = targetWidth;

            if (!canAnimate || top is null) {
                _animating = false;
                _animStart = null;
                ApplyImmediate(targetX, targetWidth);
                _positioned = true;
                return;
            }

            _fromX = _currentX;
            _fromWidth = _currentWidth;
            _animStart = null;
            _thumb.Opacity = 1;
            if (!_animating) {
                _animating = true;
                top.RequestAnimationFrame(StepGlide);
            }
        }

        void StepGlide(TimeSpan frameTime) {
            if (!_animating || _detached) return;
            if (ReducedMotion.IsOn
                || !_segment.IsEffectivelyVisible
                || TopLevel.GetTopLevel(_segment) is not { } top
                || !top.Classes.Contains(DesktopModernChrome.MotionClass)) {
                _animating = false;
                _animStart = null;
                ApplyImmediate(_lastTargetX, _lastTargetWidth);
                return;
            }

            _animStart ??= frameTime;
            var elapsed = Math.Max(0.0, (frameTime - _animStart.Value).TotalSeconds);
            var t = Math.Clamp(elapsed / GlideDuration.TotalSeconds, 0.0, 1.0);
            var eased = 1.0 - Math.Pow(1.0 - t, 3.0);

            var x = _fromX + (_lastTargetX - _fromX) * eased;
            var w = _fromWidth + (_lastTargetWidth - _fromWidth) * eased;
            ApplyImmediate(x, w);

            if (t < 1.0) top.RequestAnimationFrame(StepGlide);
            else {
                _animating = false;
                _animStart = null;
            }
        }

        void ApplyImmediate(double x, double width) {
            _currentX = x;
            _currentWidth = width;
            _translate.X = x;
            _thumb.Width = Math.Max(0, width);
            _thumb.Opacity = 1;
        }

        public void Detach() {
            if (_detached) return;
            _detached = true;
            _animating = false;
            _segment.LayoutUpdated -= OnLayoutUpdated;
            _segment.Classes.Remove("pillReady");
            if (_items is not null) {
                _items.Children.CollectionChanged -= OnChildrenCollectionChanged;
                foreach (var child in _items.Children) {
                    if (child is Button btn) btn.Classes.CollectionChanged -= OnButtonClassesChanged;
                }
                if (ReferenceEquals(_segment.Child, _wrapper)) {
                    _wrapper.Children.Clear();
                    _segment.Child = _items;
                }
            }
        }
    }
}
