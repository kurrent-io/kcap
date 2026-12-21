using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Threading;
using Capacitor.App.Services;
using Capacitor.App.Views;

namespace Capacitor.App.Tests.Unit.Views;

/// Every in-flight marker fades on PulseClock: one DispatcherTimer at ten ticks a second. A
/// keyframe animation in a style runs per marker at the display's refresh rate and keeps the
/// compositor drawing the whole window every frame, which is what a busy app's CPU went on.
public class PulseClockTests {
    [Test]
    public async Task The_clock_ticks_ten_times_a_second() =>
        await Assert.That(PulseClock.TickInterval).IsEqualTo(TimeSpan.FromMilliseconds(100));

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task No_style_pulses_a_marker_with_keyframes() {
        var offenders = await AvaloniaSession.DispatchAsync(() =>
            Animated(Application.Current!.Styles)
                .Select(style => style.Selector?.ToString() ?? "<none>")
                .Where(selector => selector.Contains("pulsing") || selector.Contains("toolRunning"))
                .ToList());
        await Assert.That(offenders).IsEmpty();
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_marker_fades_on_the_clock_while_active_and_is_steady_once_it_stops() {
        var (whileActive, clock, afterStop) = await WithMotionEnabledAsync(() => {
            var marker = new Border();
            var window = new Window { Content = marker, Width = 100, Height = 100 };
            window.Show();
            PulseClock.SetIsActive(marker, true);
            var active = marker.Opacity;
            var now = PulseClock.Opacity;
            PulseClock.SetIsActive(marker, false);
            var stopped = marker.Opacity;
            window.Close();
            Dispatcher.UIThread.RunJobs();
            return (active, now, stopped);
        });
        await Assert.That(whileActive).IsEqualTo(clock).Within(0.05);
        await Assert.That(afterStop).IsEqualTo(1.0);
    }

    /// Glass blurs only what is repainted, so a pulse over it has to repaint all of it, along with the glass
    /// that repaint reaches; other glass keeps its last paint.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_pulse_over_glass_repaints_all_of_that_glass_and_no_other() {
        var (header, overlapping, apart) = await WithMotionEnabledAsync(() => {
            using var appearance = new AppearanceScope();
            appearance.Apply(DesktopTheme.Light, DesktopLookAndFeel.Modern, reduceMotion: false);
            static BackdropBlur Glass(double x, double y) => new() {
                Width = 100, Height = 40, Margin = new Thickness(x, y, 0, 0), CornerRadius = default,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            };
            var marker = new Border {
                Width = 10, Height = 10, Margin = new Thickness(5, 5, 0, 0),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            };
            // Glass reads the brush only when it paints, so its colour tells whether it has painted since the change.
            var surface = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Colors.Red);
            var window = new Window {
                Width = 300, Height = 200,
                Content = new Panel { Children = { Glass(0, 0), Glass(80, 20), Glass(0, 120), marker } },
            };
            window.Resources["KcapSurfaceBrush"] = surface;
            window.Show();
            try {
                PulseClock.SetIsActive(marker, true);
                AppearanceScope.Pump(window);
                surface.Color = Avalonia.Media.Colors.Lime;
                PulseClock.Tick();
                using var frame = window.CaptureRenderedFrame()!;
                bool Repainted(int x, int y) => Pixel(frame, x, y) is { G: > 200, R: < 100 };
                return (Repainted(70, 10), Repainted(170, 50), Repainted(50, 150));
            } finally {
                PulseClock.SetIsActive(marker, false);
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
        await Assert.That(header).IsTrue();
        await Assert.That(overlapping).IsTrue();
        await Assert.That(apart).IsFalse();
    }

    static Avalonia.Media.Color Pixel(Avalonia.Media.Imaging.WriteableBitmap frame, int x, int y) {
        using var pixels = frame.Lock();
        var value = System.Runtime.InteropServices.Marshal.ReadInt32(pixels.Address, y * pixels.RowBytes + x * 4);
        var (first, green, third) = ((byte)value, (byte)(value >> 8), (byte)(value >> 16));
        return pixels.Format == Avalonia.Platform.PixelFormat.Rgba8888
            ? Avalonia.Media.Color.FromRgb(first, green, third)
            : Avalonia.Media.Color.FromRgb(third, green, first);
    }

    /// A collapsed section keeps its rows attached with IsVisible false, so an active marker there
    /// must not be painted on every tick: that is a render pass for something nobody can see.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_marker_in_a_collapsed_section_is_left_alone_until_the_section_shows() {
        var (whileHidden, whenShown, clock) = await WithMotionEnabledAsync(() => {
            var marker = new Border();
            var section = new Panel { IsVisible = false, Children = { marker } };
            var window = new Window { Content = section, Width = 100, Height = 100 };
            window.Show();
            PulseClock.SetIsActive(marker, true);
            PulseClock.Tick();
            var hidden = marker.Opacity;
            section.IsVisible = true;
            PulseClock.Tick();
            var shown = marker.Opacity;
            var now = PulseClock.Opacity;
            PulseClock.SetIsActive(marker, false);
            window.Close();
            Dispatcher.UIThread.RunJobs();
            return (hidden, shown, now);
        });
        await Assert.That(whileHidden).IsEqualTo(1.0);
        await Assert.That(whenShown).IsEqualTo(clock).Within(0.05);
    }

    /// The timer wakes the app ten times a second whether or not a tick paints anything, so a
    /// marker nobody can see must not keep it running.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_clock_runs_only_while_an_active_marker_shows() {
        var (whileHidden, whenShown, whenHiddenAgain) = await WithMotionEnabledAsync(() => {
            var marker = new Border();
            var section = new Panel { IsVisible = false, Children = { marker } };
            var window = new Window { Content = section, Width = 100, Height = 100 };
            window.Show();
            PulseClock.SetIsActive(marker, true);
            var hidden = PulseClock.IsRunning;
            section.IsVisible = true;
            var shown = PulseClock.IsRunning;
            section.IsVisible = false;
            var hiddenAgain = PulseClock.IsRunning;
            PulseClock.SetIsActive(marker, false);
            window.Close();
            Dispatcher.UIThread.RunJobs();
            return (hidden, shown, hiddenAgain);
        });
        await Assert.That(whileHidden).IsFalse();
        await Assert.That(whenShown).IsTrue();
        await Assert.That(whenHiddenAgain).IsFalse();
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_minimized_window_stops_the_clock_until_restored() {
        var (whileShown, whileMinimized, whenRestored, opacity, clock) = await WithMotionEnabledAsync(() => {
            var marker = new Border();
            var window = new Window { Content = marker, Width = 100, Height = 100 };
            window.Show();
            PulseClock.SetIsActive(marker, true);
            var shown = PulseClock.IsRunning;
            window.WindowState = WindowState.Minimized;
            var minimized = PulseClock.IsRunning;
            window.WindowState = WindowState.Normal;
            var restored = PulseClock.IsRunning;
            var painted = marker.Opacity;
            var now = PulseClock.Opacity;
            PulseClock.SetIsActive(marker, false);
            window.Close();
            Dispatcher.UIThread.RunJobs();
            return (shown, minimized, restored, painted, now);
        });
        await Assert.That(whileShown).IsTrue();
        await Assert.That(whileMinimized).IsFalse();
        await Assert.That(whenRestored).IsTrue();
        await Assert.That(opacity).IsEqualTo(clock).Within(0.05);
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Closing_the_window_of_the_last_marker_stops_the_clock() {
        var (whileShown, afterClose) = await WithMotionEnabledAsync(() => {
            var marker = new Border();
            var window = new Window { Content = marker, Width = 100, Height = 100 };
            window.Show();
            PulseClock.SetIsActive(marker, true);
            var shown = PulseClock.IsRunning;
            window.Close();
            Dispatcher.UIThread.RunJobs();
            var closed = PulseClock.IsRunning;
            PulseClock.SetIsActive(marker, false);
            return (shown, closed);
        });
        await Assert.That(whileShown).IsTrue();
        await Assert.That(afterClose).IsFalse();
    }

    static Task<T> WithMotionEnabledAsync<T>(Func<T> check) => AvaloniaSession.DispatchAsync(() => {
        ReducedMotion.OverrideForTesting(false);
        try {
            return check();
        } finally {
            ReducedMotion.OverrideForTesting(null);
        }
    });

    static IEnumerable<Style> Animated(IEnumerable<IStyle> styles) {
        foreach (var style in styles) {
            switch (style) {
                case Style { Animations.Count: > 0 } s:
                    yield return s;
                    break;
                case Styles nested:
                    foreach (var inner in Animated(nested)) yield return inner;
                    break;
                case StyleInclude { Loaded: { } loaded }:
                    foreach (var inner in Animated([loaded])) yield return inner;
                    break;
            }
        }
    }
}
