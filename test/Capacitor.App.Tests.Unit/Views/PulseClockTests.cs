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

    /// Avalonia repaints one rectangle around all that changed, and glass blurs only what is repainted. So a pulse
    /// over glass has to repaint all the glass that rectangle reaches, overlapping or not; the rest keeps its last
    /// paint. The change a pulse makes as it stops is no different.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_pulse_over_glass_repaints_all_the_glass_its_repaint_reaches_and_no_other(bool stops) {
        var (header, overlapping, between, apart) = await WithMotionEnabledAsync(() => {
            using var appearance = new AppearanceScope();
            appearance.Apply(DesktopTheme.Light, DesktopLookAndFeel.Modern, reduceMotion: false);
            static BackdropBlur Glass(double x, double y, double width = 100) => new() {
                Width = width, Height = 40, Margin = new Thickness(x, y, 0, 0), CornerRadius = default,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            };
            var marker = new Border {
                Width = 10, Height = 10, Margin = new Thickness(5, 5, 0, 0),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            };
            // Glass reads the brush only when it paints, so its colour tells whether it has painted since the change.
            var surface = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Colors.Red);
            var window = new Window {
                Width = 300, Height = 200, Resources = { ["KcapSurfaceBrush"] = surface },
                Content = new Panel { Children = { Glass(0, 45, width: 60), Glass(0, 0), Glass(80, 20), Glass(0, 140), marker } },
            };
            window.Show();
            try {
                PulseClock.SetIsActive(marker, true);
                // A new window's first paint can take more than one frame to land, and would pick up the new colour.
                for (var frames = 0; frames < 50; frames++) {
                    AppearanceScope.Pump(window);
                    using var painted = window.CaptureRenderedFrame();
                    if (painted is not null && Pixel(painted, 50, 170) is { R: > 200, G: < 100 }) break;
                }
                surface.Color = Avalonia.Media.Colors.Lime;
                if (stops) PulseClock.SetIsActive(marker, false);
                else {
                    // Out of the fade's range, so the tick has a change to make wherever the clock is.
                    marker.Opacity = 0;
                    PulseClock.Tick();
                }
                using var frame = window.CaptureRenderedFrame()!;
                bool Repainted(int x, int y) => Pixel(frame, x, y) is { G: > 200, R: < 100 };
                return (Repainted(70, 10), Repainted(170, 50), Repainted(30, 75), Repainted(50, 170));
            } finally {
                PulseClock.SetIsActive(marker, false);
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
        await Assert.That(header).IsTrue();
        await Assert.That(overlapping).IsTrue();
        await Assert.That(between).IsTrue();
        await Assert.That(apart).IsFalse();
    }

    /// Markers often stop together, such as a session's in the rail and in its header, and one frame shows both. A slow
    /// frame does too when they stop in separate UI turns.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Markers_that_stop_before_one_frame_repaint_the_glass_lying_between_them(bool inSeparateTurns) {
        var repainted = await WithMotionEnabledAsync(() => {
            using var appearance = new AppearanceScope();
            appearance.Apply(DesktopTheme.Light, DesktopLookAndFeel.Modern, reduceMotion: false);
            static T At<T>(T control, double x, double y, double width, double height) where T : Control {
                (control.Width, control.Height, control.Margin) = (width, height, new Thickness(x, y, 0, 0));
                control.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
                control.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
                return control;
            }
            var (first, second) = (At(new Border(), 5, 5, 10, 10), At(new Border(), 280, 180, 10, 10));
            var surface = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Colors.Red);
            var window = new Window {
                Width = 300, Height = 200, Resources = { ["KcapSurfaceBrush"] = surface },
                Content = new Panel { Children = { At(new BackdropBlur { CornerRadius = default }, 100, 80, 100, 40), first, second } },
            };
            window.Show();
            try {
                PulseClock.SetIsActive(first, true);
                PulseClock.SetIsActive(second, true);
                for (var frames = 0; frames < 50; frames++) {
                    AppearanceScope.Pump(window);
                    using var painted = window.CaptureRenderedFrame();
                    if (painted is not null && Pixel(painted, 150, 100) is { R: > 200, G: < 100 }) break;
                }
                surface.Color = Avalonia.Media.Colors.Lime;
                PulseClock.SetIsActive(first, false);
                // Everything queued runs, but no frame is drawn.
                if (inSeparateTurns) Dispatcher.UIThread.RunJobs();
                PulseClock.SetIsActive(second, false);
                using var frame = window.CaptureRenderedFrame()!;
                return Pixel(frame, 150, 100) is { G: > 200, R: < 100 };
            } finally {
                PulseClock.SetIsActive(first, false);
                PulseClock.SetIsActive(second, false);
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
        await Assert.That(repainted).IsTrue();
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
