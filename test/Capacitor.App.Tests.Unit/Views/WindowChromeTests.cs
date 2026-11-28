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

    /// Desktop windows share one mouse device, which counts a click in one window and a press at the same
    /// spot in another as a double-click. Headless windows get a device each, so the test delivers the
    /// second press as that shared device would; the same press right after one in this window proves it
    /// reaches the double-click path.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_press_after_a_click_in_another_window_is_not_a_double_click() {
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
                void SharedDeviceSecondClick() => strip.RaiseEvent(new PointerPressedEventArgs(strip,
                    new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, point, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None, clickCount: 2));

                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                other.MouseDown(point, MouseButton.Left);
                other.MouseUp(point, MouseButton.Left);
                SharedDeviceSecondClick();
                await Assert.That(window.WindowState).IsEqualTo(WindowState.Normal);

                SharedDeviceSecondClick();
                await Assert.That(handled).IsEquivalentTo([false, false, true], CollectionOrdering.Matching);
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
}
