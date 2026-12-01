using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Capacitor.App.Services;

namespace Capacitor.App.Views;

/// Plays a subtle compositor-friendly entrance (opacity + small vertical settle) whenever a surface flips
/// from hidden to visible in Modern mode, snapping immediately when Reduce motion is active.
public static class SurfaceReveal {
    static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(150);

    public static readonly AttachedProperty<double> SlideYProperty =
        AvaloniaProperty.RegisterAttached<Control, double>("SlideY", typeof(SurfaceReveal));

    static readonly AttachedProperty<Runner?> RunnerProperty =
        AvaloniaProperty.RegisterAttached<Control, Runner?>("Runner", typeof(SurfaceReveal));

    static SurfaceReveal() {
        SlideYProperty.Changed.AddClassHandler<Control>((control, e) => {
            var offset = e.GetNewValue<double>();
            if (Math.Abs(offset) > 0.01) {
                if (control.GetValue(RunnerProperty) is { } existing) existing.OffsetY = offset;
                else control.SetValue(RunnerProperty, new Runner(control, offset));
            } else if (control.GetValue(RunnerProperty) is { } runner) {
                runner.Dispose();
                control.SetValue(RunnerProperty, null);
            }
        });
    }

    public static double GetSlideY(Control element) => element.GetValue(SlideYProperty);
    public static void SetSlideY(Control element, double value) => element.SetValue(SlideYProperty, value);

    sealed class Runner : IDisposable {
        readonly Control _target;
        readonly TranslateTransform _transform = new();
        bool _wasVisible;
        bool _running;
        TimeSpan? _startTime;
        bool _disposed;

        public double OffsetY { get; set; }

        public Runner(Control target, double offsetY) {
            _target = target;
            OffsetY = offsetY;
            _wasVisible = target.IsEffectivelyVisible;
            target.PropertyChanged += OnPropertyChanged;
            target.AttachedToVisualTree += OnAttached;
        }

        void OnAttached(object? sender, VisualTreeAttachmentEventArgs e) => _wasVisible = _target.IsEffectivelyVisible;

        void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e) {
            if (_disposed || e.Property != Visual.IsVisibleProperty) return;
            var nowVisible = _target.IsEffectivelyVisible;
            if (nowVisible && !_wasVisible) Trigger();
            else if (!nowVisible && _running) Reset();
            _wasVisible = nowVisible;
        }

        void Trigger() {
            if (ReducedMotion.IsOn
                || TopLevel.GetTopLevel(_target) is not { } top
                || !top.Classes.Contains(DesktopModernChrome.MotionClass)) {
                Reset();
                return;
            }
            _startTime = null;
            _target.Opacity = 0.0;
            _transform.Y = OffsetY;
            _target.RenderTransform = _transform;
            if (!_running) {
                _running = true;
                top.RequestAnimationFrame(Step);
            }
        }

        void Step(TimeSpan frameTime) {
            if (!_running || _disposed) return;
            if (ReducedMotion.IsOn
                || !_target.IsEffectivelyVisible
                || TopLevel.GetTopLevel(_target) is not { } top
                || !top.Classes.Contains(DesktopModernChrome.MotionClass)) {
                Reset();
                return;
            }
            _startTime ??= frameTime;
            var elapsed = Math.Max(0.0, (frameTime - _startTime.Value).TotalSeconds);
            var t = Math.Clamp(elapsed / Duration.TotalSeconds, 0.0, 1.0);
            var eased = 1.0 - Math.Pow(1.0 - t, 3.0);
            _target.Opacity = 0.25 + 0.75 * eased;
            _transform.Y = OffsetY * (1.0 - eased);
            if (t < 1.0) top.RequestAnimationFrame(Step);
            else Reset();
        }

        void Reset() {
            _running = false;
            _startTime = null;
            _target.ClearValue(Visual.OpacityProperty);
            _target.ClearValue(Visual.RenderTransformProperty);
        }

        public void Dispose() {
            if (_disposed) return;
            _disposed = true;
            _target.PropertyChanged -= OnPropertyChanged;
            _target.AttachedToVisualTree -= OnAttached;
            Reset();
        }
    }
}
