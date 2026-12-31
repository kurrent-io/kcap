using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Capacitor.App.Services;
using Capacitor.App.Views;

namespace Capacitor.App.Tests.Unit.Services;

public class PaneLayoutMemoryTests {
    [Test]
    public async Task Missing_or_invalid_width_uses_the_minimum() {
        await Assert.That(PaneLayoutMemory.Resolve(null, 330)).IsEqualTo(330);
        await Assert.That(PaneLayoutMemory.Resolve(double.NaN, 330)).IsEqualTo(330);
    }

    [Test]
    public async Task Saved_width_is_raised_to_the_minimum_and_otherwise_kept() {
        await Assert.That(PaneLayoutMemory.Resolve(212, 330)).IsEqualTo(330);
        await Assert.That(PaneLayoutMemory.Resolve(5000, 330)).IsEqualTo(5000);
    }

    [Test]
    public async Task A_pane_rounded_just_below_its_minimum_does_not_hide() {
        await Assert.That(PaneLayout.HidesAt(329.6, 330)).IsFalse();
        await Assert.That(PaneLayout.HidesAt(300, 330)).IsTrue();
    }

    [Test]
    public async Task Every_change_is_persisted_and_restored() {
        using var tmp = TempDir.WithPathTo("app-state.json", out var path);
        var store = new AppStateStore(path);
        var panes = new PaneLayout();
        PaneLayoutMemory.Attach(panes, store);

        panes.RailWidth = 412;
        panes.ContextWidth = 500;
        panes.ContextCollapsed = true;
        panes.RailCollapsed = true;

        var state = await WaitForAsync(store, s => s.RailCollapsed);
        var restored = new PaneLayout();
        PaneLayoutMemory.Apply(restored, state);
        await Assert.That(restored.RailWidth).IsEqualTo(412);
        await Assert.That(restored.RailCollapsed).IsTrue();
        await Assert.That(restored.ContextWidth).IsEqualTo(500);
        await Assert.That(restored.ContextCollapsed).IsTrue();
    }

    /// A width saved on a larger screen, or a long drag, must leave the content beside it usable,
    /// including a session beside its open details pane.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_rail_never_lays_out_wider_than_the_content_beside_it_can_spare() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var window = new MainWindow { Width = 1400, Height = 800 };
            window.Panes.RailWidth = 5000;
            window.Show();
            window.UpdateLayout();
            await Assert.That(window.SessionRail.Bounds.Width)
                .IsEqualTo(1400 - PaneLayout.ContextMinWidth - PaneLayout.SessionMinWidth);

            window.Panes.ContextCollapsed = true;
            window.UpdateLayout();
            await Assert.That(window.SessionRail.Bounds.Width).IsEqualTo(1400 - PaneLayout.ContentMinWidth);
            window.Close();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_finished_rail_drag_updates_the_layout() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var window = new MainWindow { Width = 1400, Height = 800 };
            window.Show();
            DragRailTo(window, 412);
            await Assert.That(window.Panes.RailWidth).IsEqualTo(412);
            await Assert.That(window.Panes.RailCollapsed).IsFalse();
            window.Close();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_rail_released_below_its_minimum_hides_and_reopens_at_the_minimum() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var window = new MainWindow { Width = 1400, Height = 800 };
            window.Panes.RailWidth = 400;
            window.Show();
            DragRailTo(window, 200);
            await Assert.That(window.Panes.RailCollapsed).IsTrue();
            await Assert.That(window.SessionRail.Opacity).IsEqualTo(1);

            window.RailToggleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            await Assert.That(window.SessionRail.Bounds.Width).IsEqualTo(PaneLayout.RailMinWidth);
            window.Close();
        });
    }

    /// One toggle hides and shows the rail from the same window position, so a second click undoes the first.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Collapsing_the_rail_gives_its_whole_width_to_the_content_and_the_unmoved_toggle_brings_it_back() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var window = new MainWindow { Width = 1400, Height = 800 };
            window.Panes.RailWidth = 400;
            window.Show();
            window.UpdateLayout();
            var toggle = window.RailToggleButton;
            Point Place() => toggle.TranslatePoint(default, window)!.Value;
            var expanded = Place();

            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            await Assert.That(window.Panes.RailCollapsed).IsTrue();
            await Assert.That(window.SessionRail.IsVisible).IsFalse();
            await Assert.That(window.RailSplitter.IsVisible).IsFalse();
            await Assert.That(window.ContentPane.Bounds.X).IsEqualTo(0);
            await Assert.That(window.ContentPane.Bounds.Width).IsEqualTo(1400);
            await Assert.That(toggle.IsEffectivelyVisible).IsTrue();
            await Assert.That(Place()).IsEqualTo(expanded);
            await Assert.That(Place().Y + toggle.Bounds.Height).IsLessThanOrEqualTo(44);

            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            await Assert.That(window.SessionRail.Bounds.Width).IsEqualTo(400);
            await Assert.That(Place()).IsEqualTo(expanded);
            window.Close();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_sidebar_shortcut_toggles_the_rail() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var window = new MainWindow { Width = 1400, Height = 800 };
            var modifier = ShortcutLabels.UsesCommandKey ? RawInputModifiers.Meta : RawInputModifiers.Control;
            window.Show();
            window.KeyPressQwerty(PhysicalKey.B, modifier);
            await Assert.That(window.Panes.RailCollapsed).IsTrue();
            window.KeyPressQwerty(PhysicalKey.B, modifier);
            await Assert.That(window.Panes.RailCollapsed).IsFalse();
            window.Close();
        });
    }

    /// Back and forward stay beside the toggle on its line whether the rail shows or not.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Back_and_forward_stay_beside_the_toggle_in_both_rail_states() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var window = new MainWindow { Width = 1400, Height = 800 };
            window.Show();
            window.UpdateLayout();
            Point Middle(Control c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value;
            var back = Middle(window.BackButton);
            var forward = Middle(window.ForwardButton);
            await Assert.That(back.Y).IsEqualTo(Middle(window.RailToggleButton).Y).Within(0.5);
            await Assert.That(back.X).IsGreaterThan(Middle(window.RailToggleButton).X);

            window.Panes.RailCollapsed = true;
            window.UpdateLayout();
            await Assert.That(window.BackButton.IsEffectivelyVisible).IsTrue();
            await Assert.That(Middle(window.BackButton)).IsEqualTo(back);
            await Assert.That(Middle(window.ForwardButton)).IsEqualTo(forward);
            window.Close();
        });
    }

    /// While the rail is collapsed the header starts below the window controls' row, keeping its leading edge,
    /// and gives the height back once the rail shows again.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_session_header_starts_below_the_window_controls_while_the_rail_is_collapsed() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var window = new MainWindow { Width = 1400, Height = 800 };
            var view = new WorkspaceView();
            window.ContentPane.Children.Insert(0, view);
            window.Show();
            window.UpdateLayout();
            var title = view.FindControl<SessionTitleEditor>("WorkspaceTitle")!;
            // Measured from the content pane, which the rail moves.
            Point TitleOrigin() => title.TranslatePoint(default, window.ContentPane)!.Value;
            var expanded = TitleOrigin();

            window.Panes.RailCollapsed = true;
            window.UpdateLayout();
            var controlsBottom = window.RailToggleButton.TranslatePoint(new Point(0, window.RailToggleButton.Bounds.Height), window.ContentPane)!.Value.Y;
            await Assert.That(TitleOrigin().Y).IsGreaterThan(controlsBottom);
            await Assert.That(TitleOrigin().X).IsEqualTo(expanded.X);

            window.Panes.RailCollapsed = false;
            window.UpdateLayout();
            await Assert.That(TitleOrigin()).IsEqualTo(expanded);
            window.Close();
        });
    }

    /// A wide saved width or a long drag must leave the session beside the details pane usable.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_details_pane_never_lays_out_wider_than_the_session_beside_it_can_spare() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var window = new MainWindow { Width = 1400, Height = 800 };
            window.Panes.RailCollapsed = true;
            window.Panes.ContextWidth = 5000;
            var view = new WorkspaceView();
            window.ContentPane.Children.Add(view);
            window.Show();
            window.UpdateLayout();
            var pane = view.FindControl<WorkContextView>("WorkContextHost")!;
            await Assert.That(pane.Bounds.Width).IsEqualTo(view.Bounds.Width - PaneLayout.SessionMinWidth);
            window.Close();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_details_pane_hides_from_its_own_header_and_shows_from_the_session_header() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var window = new MainWindow { Width = 1400, Height = 800 };
            window.Panes.ContextWidth = 450;
            var view = new WorkspaceView();
            window.ContentPane.Children.Add(view);
            window.Show();
            window.UpdateLayout();
            var pane = view.FindControl<WorkContextView>("WorkContextHost")!;
            var show = view.FindControl<Button>("ContextShowButton")!;
            await Assert.That(pane.Bounds.Width).IsEqualTo(450);
            await Assert.That(show.IsVisible).IsFalse();

            pane.HideButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            await Assert.That(window.Panes.ContextCollapsed).IsTrue();
            await Assert.That(pane.IsEffectivelyVisible).IsFalse();
            await Assert.That(show.IsVisible).IsTrue();

            show.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            await Assert.That(pane.Bounds.Width).IsEqualTo(450);
            window.Close();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Clicking_hide_and_show_hands_focus_across_without_the_keyboard_ring() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var window = new MainWindow { Width = 1400, Height = 800 };
            window.Panes.ContextWidth = 450;
            var view = new WorkspaceView();
            window.ContentPane.Children.Add(view);
            void Settle() {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
            }
            void Click(Control target) {
                var centre = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
                window.MouseDown(centre, MouseButton.Left);
                window.MouseUp(centre, MouseButton.Left);
                Settle();
            }
            window.Show();
            try {
                Settle();
                var pane = view.FindControl<WorkContextView>("WorkContextHost")!;
                var show = view.FindControl<Button>("ContextShowButton")!;

                Click(pane.HideButton);
                await Assert.That(window.Panes.ContextCollapsed).IsTrue();
                await Assert.That(show.IsFocused).IsTrue();
                await Assert.That(show.Classes.Contains(":focus-visible")).IsFalse();

                Click(show);
                await Assert.That(pane.IsEffectivelyVisible).IsTrue();
                await Assert.That(pane.HideButton.IsFocused).IsTrue();
                await Assert.That(pane.HideButton.Classes.Contains(":focus-visible")).IsFalse();
            } finally { window.Close(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Narrow_local_and_remote_workspaces_keep_details_reachable_by_keyboard(bool remote) {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var window = new MainWindow { Width = WindowSizeMemory.MinWidth, Height = WindowSizeMemory.MinHeight };
            window.Panes.ContextWidth = 380;
            UserControl view = remote ? new RemoteSessionView() : new WorkspaceView();
            window.ContentPane.Children.Add(view);
            void Settle() {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
            }
            void Resize(double width) {
                window.Width = width;
                Settle();
            }
            window.Show();
            try {
                Settle();
                var pane = view.FindControl<WorkContextView>("WorkContextHost")!;
                var show = view.FindControl<Button>("ContextShowButton")!;
                await Assert.That(pane.IsEffectivelyVisible).IsFalse();
                await Assert.That(window.Panes.ContextCollapsed).IsFalse();

                await Assert.That(show.Focus(NavigationMethod.Tab)).IsTrue();
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                Settle();
                await Assert.That(pane.IsEffectivelyVisible).IsTrue();
                await Assert.That(pane.HideButton.IsFocused).IsTrue();
                await Assert.That(pane.HideButton.Classes.Contains(":focus-visible")).IsTrue();

                Resize(WindowSizeMemory.DefaultWidth);
                await Assert.That(view.Bounds.Width).IsGreaterThanOrEqualTo(ContextPaneFit.RoomNeeded);
                Resize(WindowSizeMemory.MinWidth);
                await Assert.That(pane.IsEffectivelyVisible).IsFalse();
                await Assert.That(show.IsFocused).IsTrue();
                await Assert.That(window.Panes.ContextWidth).IsEqualTo(380);

                Resize(WindowSizeMemory.DefaultWidth);
                await Assert.That(pane.HideButton.IsFocused).IsTrue();
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                Settle();
                await Assert.That(show.IsFocused).IsTrue();
                await Assert.That(show.Classes.Contains(":focus-visible")).IsTrue();
                await Assert.That(window.Panes.ContextCollapsed).IsTrue();

                Resize(WindowSizeMemory.MinWidth);
                Resize(WindowSizeMemory.DefaultWidth);
                await Assert.That(pane.IsEffectivelyVisible).IsFalse();
            } finally { window.Close(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_details_pane_released_below_its_minimum_hides_and_reopens_at_the_minimum() {
        await AvaloniaSession.RunOnUiAsync(async () => {
            var window = new MainWindow { Width = 1400, Height = 800 };
            window.Panes.ContextWidth = 450;
            var view = new WorkspaceView();
            window.ContentPane.Children.Add(view);
            window.Show();
            view.SplitGrid.ColumnDefinitions[1].Width = new GridLength(150);
            window.UpdateLayout();
            view.ContextSplitter.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragCompletedEvent, Vector = new Vector(300, 0) });
            await Assert.That(window.Panes.ContextCollapsed).IsTrue();

            view.FindControl<Button>("ContextShowButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            await Assert.That(view.FindControl<WorkContextView>("WorkContextHost")!.Bounds.Width).IsEqualTo(PaneLayout.ContextMinWidth);
            window.Close();
        });
    }

    static void DragRailTo(MainWindow window, double width) {
        window.SessionsSurface.ColumnDefinitions[0].Width = new GridLength(width);
        window.UpdateLayout();
        window.RailSplitter.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragCompletedEvent, Vector = default });
    }

    // Saves are fire-and-forget.
    static async Task<AppState> WaitForAsync(AppStateStore store, Func<AppState, bool> done) {
        for (var i = 0; i < 100; i++) {
            var state = await store.LoadAsync();
            if (done(state)) return state;
            await Task.Delay(20);
        }

        return await store.LoadAsync();
    }
}
