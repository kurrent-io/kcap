using System.Collections.Specialized;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Capacitor.App.Services;

namespace Capacitor.App.Views;

/// Attaches a sliding capsule thumb behind <c>Border.kcapSegment</c> items in Modern mode so switching
/// tabs glides smoothly between active items while updating text and accessibility states immediately.
public static class SegmentPill {
    static readonly Easing GlideEasing = new SplineEasing(0.22, 1.0, 0.36, 1.0);
    static readonly TimeSpan GlideDuration = TimeSpan.FromMilliseconds(180);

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
        readonly Transitions _thumbTransitions;
        readonly Transitions _translateTransitions;
        bool _positioned;
        bool _detached;

        public Host(Border segment) {
            _segment = segment;
            _thumbTransitions = [
                new DoubleTransition { Property = Layoutable.WidthProperty, Duration = GlideDuration, Easing = GlideEasing },
            ];
            _translateTransitions = [
                new DoubleTransition { Property = TranslateTransform.XProperty, Duration = GlideDuration, Easing = GlideEasing },
            ];
            _thumb = new Border {
                Classes = { "kcapSegmentThumb" },
                CornerRadius = new CornerRadius(999),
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
            Sync(animate: false);
        }

        void HookChildren(StackPanel stack) {
            foreach (var child in stack.Children) {
                if (child is not Button btn) continue;
                btn.Classes.CollectionChanged -= OnButtonClassesChanged;
                btn.Classes.CollectionChanged += OnButtonClassesChanged;
            }
        }

        void OnButtonClassesChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
            Dispatcher.UIThread.Post(() => Sync(animate: true), DispatcherPriority.Render);

        void OnLayoutUpdated(object? sender, EventArgs e) => Sync(animate: _positioned);

        void Sync(bool animate) {
            if (_detached || _items is null) return;
            Button? active = null;
            foreach (var child in _items.Children) {
                if (child is Button { IsVisible: true } btn && btn.Classes.Contains("active")) {
                    active = btn;
                    break;
                }
            }

            if (active is null || active.Bounds.Width <= 0) {
                _thumb.Opacity = 0;
                _positioned = false;
                return;
            }

            var targetX = active.Bounds.X;
            var targetWidth = active.Bounds.Width;
            var canAnimate = animate
                && _positioned
                && !ReducedMotion.IsOn
                && TopLevel.GetTopLevel(_segment)?.Classes.Contains(DesktopModernChrome.MotionClass) == true;

            if (!canAnimate) {
                _thumb.Transitions = null;
                _translate.Transitions = null;
                _thumb.Width = targetWidth;
                _translate.X = targetX;
                _thumb.Opacity = 1;
                _positioned = true;
                return;
            }

            if (Math.Abs(_thumb.Width - targetWidth) < 0.5 && Math.Abs(_translate.X - targetX) < 0.5 && _thumb.Opacity >= 1)
                return;

            _thumb.Transitions = _thumbTransitions;
            _translate.Transitions = _translateTransitions;
            _thumb.Width = targetWidth;
            _translate.X = targetX;
            _thumb.Opacity = 1;
        }

        public void Detach() {
            if (_detached) return;
            _detached = true;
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
