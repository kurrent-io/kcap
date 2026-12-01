using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Capacitor.App.Views;
using TUnit.Assertions.Enums;

namespace Capacitor.App.Tests.Unit.Views;

public class WindowChromeTests {
    [Test]
    [Arguments(WindowState.Normal, null, WindowState.Maximized)]
    [Arguments(WindowState.Maximized, null, WindowState.Normal)]
    [Arguments(WindowState.Normal, "Maximize", WindowState.Maximized)]
    [Arguments(WindowState.Maximized, "Maximize", WindowState.Normal)]
    [Arguments(WindowState.Maximized, "Minimize", WindowState.Minimized)]
    [Arguments(WindowState.Normal, "None", WindowState.Normal)]
    public async Task Double_click_uses_the_platform_action(WindowState current, string? action, WindowState expected) {
        await Assert.That(WindowChrome.DoubleClickState(current, action)).IsEqualTo(expected);
    }

    /// A right press then a left one must start a drag, not toggle the window as a title-bar double-click.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_left_press_after_a_right_press_is_not_a_double_click() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var strip = new Border { Background = Brushes.Transparent };
            var window = new Window { Content = strip, Width = 400, Height = 300 };
            var handled = new List<bool>();
            strip.PointerPressed += (_, e) => {
                WindowChrome.BeginDrag(strip, e);
                handled.Add(e.Handled);
            };

            window.Show();
            try {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();

                var point = new Point(42, 21);
                window.MouseDown(point, MouseButton.Right);
                window.MouseUp(point, MouseButton.Right);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);

                await Assert.That(handled).IsEquivalentTo([false, false], CollectionOrdering.Matching);
                await Assert.That(window.WindowState).IsEqualTo(WindowState.Normal);
            } finally {
                window.Close();
            }
        });
    }

    /// Desktop windows share one mouse device, so a click in another window followed by a double-click
    /// here at the same spot arrives as clicks 1, 2 and 3. Headless windows get a device each, so the
    /// test delivers this window's presses with the counts the shared device would give them.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_double_click_after_a_click_in_another_window_counts_from_this_window() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var strip = new Border { Background = Brushes.Transparent };
            var window = new Window { Content = strip, Width = 400, Height = 300 };
            var other = new Window { Content = new Border { Background = Brushes.Transparent }, Width = 400, Height = 300 };
            var handled = new List<bool>();
            strip.PointerPressed += (_, e) => {
                WindowChrome.BeginDrag(strip, e);
                handled.Add(e.Handled);
            };

            window.Show();
            other.Show();
            try {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                other.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();

                var point = new Point(42, 21);
                void SharedDeviceClick(int clickCount) => strip.RaiseEvent(new PointerPressedEventArgs(strip,
                    new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, point, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None, clickCount));

                other.MouseDown(point, MouseButton.Left);
                other.MouseUp(point, MouseButton.Left);
                SharedDeviceClick(2);
                await Assert.That(window.WindowState).IsEqualTo(WindowState.Normal);

                SharedDeviceClick(3);
                await Assert.That(handled).IsEquivalentTo([false, true], CollectionOrdering.Matching);
            } finally {
                other.Close();
                window.Close();
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_second_title_bar_press_is_consumed_even_in_a_fixed_size_window() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var strip = new Border { Background = Brushes.Transparent };
            var window = new Window { Content = strip, Width = 400, Height = 300, CanResize = false };
            var handled = new List<bool>();
            strip.PointerPressed += (_, e) => {
                WindowChrome.BeginDrag(strip, e);
                handled.Add(e.Handled);
            };

            window.Show();
            try {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();

                var point = new Point(42, 21);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);

                await Assert.That(handled).IsEquivalentTo([false, true], CollectionOrdering.Matching);
                await Assert.That(window.WindowState).IsEqualTo(WindowState.Normal);
            } finally {
                window.Close();
            }
        });
    }

    /// The second press of a double-click is consumed only where the header stands in for the title bar.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task A_pane_header_acts_as_the_title_bar_only_outside_modern(bool modern, bool consumed) {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var header = new Border { Background = Brushes.Transparent };
            var window = new Window { Content = header, Width = 400, Height = 300, CanResize = false };
            if (modern) window.Classes.Add(DesktopModernChrome.ModernClass);
            var handled = new List<bool>();
            header.PointerPressed += (_, e) => {
                WindowChrome.BeginHeaderDrag(header, e);
                handled.Add(e.Handled);
            };

            window.Show();
            try {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();

                var point = new Point(42, 21);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);

                await Assert.That(handled).IsEquivalentTo([false, consumed], CollectionOrdering.Matching);
            } finally {
                window.Close();
            }
        });
    }
}
