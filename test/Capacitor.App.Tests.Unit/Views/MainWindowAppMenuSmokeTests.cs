using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;
using static Capacitor.Tests.Helpers.FakeDaemonClientService;

namespace Capacitor.App.Tests.Unit.Views;

public class MainWindowAppMenuSmokeTests {
    sealed class Host : IDisposable {
        public MainWindow Window { get; }
        MainWindowViewModel Vm { get; }

        public Host(bool inWindow, RecordingOpener? opener = null) {
            var service = new FakeDaemonClientService();
            service.SnapshotsSubject.OnNext(Snap());
            Vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
                appMenuInWindow: inWindow, opener: opener);
            Window = new MainWindow { DataContext = Vm };
            new AppMenuBar(opener ?? new RecordingOpener(), () => [Window], () => null, inWindow: true).Attach(Window);
            Window.Show();
            Dispatcher.UIThread.RunJobs();
        }

        public Button MenuButton => Window.FindControl<Button>("AppMenuButton")!;
        public Flyout Menu => (Flyout)MenuButton.Flyout!;
        public StackPanel Rows => Window.FindControl<StackPanel>("AppMenuRows")!;

        public Button Row(string header) =>
            Rows.Children.OfType<Button>().Single(b => AutomationProperties.GetName(b) == header);

        public void TapAlt() {
            Window.KeyPress(Key.LeftAlt, RawInputModifiers.Alt, PhysicalKey.AltLeft, null);
            Window.KeyRelease(Key.LeftAlt, RawInputModifiers.None, PhysicalKey.AltLeft, null);
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose() {
            Window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(true)]
    [Arguments(false)]
    public Task The_menu_button_shows_only_where_no_native_menu_bar_is_drawn(bool inWindow) => AvaloniaSession.RunOnUiAsync(async () => {
        using var host = new Host(inWindow);

        await Assert.That(host.MenuButton.IsEffectivelyVisible).IsEqualTo(inWindow);
        await Assert.That(AutomationProperties.GetName(host.MenuButton)).IsEqualTo("Menu");
    });

    /// The rows come from the same native menus macOS draws in its menu bar, in the app, Window and
    /// Help order, with the version beneath them.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_menu_draws_the_native_menus_and_runs_their_items() => AvaloniaSession.RunOnUiAsync(async () => {
        var opener = new RecordingOpener();
        using var host = new Host(inWindow: true, opener);
        host.Menu.ShowAt(host.MenuButton);
        Dispatcher.UIThread.RunJobs();

        var headers = host.Rows.Children.OfType<Button>().Select(b => AutomationProperties.GetName(b) ?? "").ToList();
        await Assert.That(headers).Contains("Settings…");
        await Assert.That(string.Join("|", headers.SkipWhile(h => h != "Refresh"))).IsEqualTo(
            "Refresh|Search Sessions…|Back|Forward|Toggle Full Screen|Launch approvals…|kcap Documentation|Changelog|Report a Bug…|Send Feedback…");
        await Assert.That(host.Window.FindControl<TextBlock>("AppMenuVersionText")!.Text).StartsWith("Desktop app ");
        await Assert.That(host.Row("Back").IsEffectivelyEnabled).IsFalse();

        MainWindowSmokeTests.ClickFlyoutButton(host.Row("Changelog"));
        Dispatcher.UIThread.RunJobs();
        await Assert.That(host.Menu.IsOpen).IsFalse();
        await Assert.That(opener.Opened).IsEquivalentTo([AppMenuBar.ChangelogUrl]);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_palette_opens_from_the_app_menu_and_returns_focus_on_escape_or_rollback() => AvaloniaSession.RunOnUiAsync(async () => {
        using var host = new Host(inWindow: true);
        var window = host.Window;
        var previous = window.FindControl<Button>("RailToggleButton")!;
        previous.Focus();
        var modifier = ShortcutLabels.UsesCommandKey ? RawInputModifiers.Meta : RawInputModifiers.Control;
        void OpenByShortcut() => window.KeyPressQwerty(PhysicalKey.P, modifier | RawInputModifiers.Shift);
        CommandPalette? Palette() => window.FindDescendantOfType<CommandPalette>();

        OpenByShortcut();
        await Assert.That(Palette()).IsNull();
        window.Resources[MainWindow.CommandPaletteResource] = true;
        host.Menu.ShowAt(host.MenuButton);
        Dispatcher.UIThread.RunJobs();
        MainWindowSmokeTests.ClickFlyoutButton(host.Row("Command Palette…"));
        Dispatcher.UIThread.RunJobs();

        var palette = Palette()!;
        await Assert.That(palette.QueryField.IsFocused).IsTrue();
        window.KeyTextInput("unmatched");
        Dispatcher.UIThread.RunJobs();
        await Assert.That(palette.FindControl<TextBlock>("EmptyResults")!.IsEffectivelyVisible).IsTrue();
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await Assert.That(previous.IsFocused).IsTrue();

        OpenByShortcut();
        Dispatcher.UIThread.RunJobs();
        await Assert.That(Palette()?.QueryField.IsFocused).IsTrue();
        window.Resources.Remove(MainWindow.CommandPaletteResource);
        Dispatcher.UIThread.RunJobs();
        await Assert.That(Palette()).IsNull();
        await Assert.That(previous.IsFocused).IsTrue();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Palette_keyboard_selection_runs_existing_actions_and_keeps_session_search_available() => AvaloniaSession.RunOnUiAsync(async () => {
        using var host = new SearchWindowHost();
        var window = host.Window;
        window.Resources[MainWindow.CommandPaletteResource] = true;
        var modifier = ShortcutLabels.UsesCommandKey ? RawInputModifiers.Meta : RawInputModifiers.Control;
        window.KeyPressQwerty(PhysicalKey.P, modifier | RawInputModifiers.Shift);
        host.Settle();

        var palette = window.FindDescendantOfType<CommandPalette>()!;
        await Assert.That(palette.QueryField.IsFocused).IsTrue();
        var commands = palette.GetVisualDescendants().OfType<Button>().Select(AutomationProperties.GetName).ToArray();
        await Assert.That(commands).Contains("Search sessions");
        await Assert.That(commands).DoesNotContain("Back");
        await Assert.That(commands).DoesNotContain("Settings");

        window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        await Assert.That(palette.QueryField.IsFocused).IsTrue();
        window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        host.Settle();
        await Assert.That(host.Vm.IsSearchOpen).IsTrue();
        await Assert.That(window.FindDescendantOfType<CommandPalette>()).IsNull();

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        host.Settle();
        await Assert.That(host.Vm.IsSearchOpen).IsFalse();
        window.KeyPressQwerty(PhysicalKey.K, modifier);
        host.Settle();
        await Assert.That(host.Vm.IsSearchOpen).IsTrue();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Typing_filters_the_palette_and_Enter_runs_the_only_match() => AvaloniaSession.RunOnUiAsync(async () => {
        using var host = new Host(inWindow: true);
        var window = host.Window;
        window.Resources[MainWindow.CommandPaletteResource] = true;
        var collapsed = window.Panes.RailCollapsed;
        var modifier = ShortcutLabels.UsesCommandKey ? RawInputModifiers.Meta : RawInputModifiers.Control;
        window.KeyPressQwerty(PhysicalKey.P, modifier | RawInputModifiers.Shift);
        Dispatcher.UIThread.RunJobs();

        window.KeyTextInput("sidebar");
        Dispatcher.UIThread.RunJobs();
        var palette = window.FindDescendantOfType<CommandPalette>()!;
        var rows = palette.GetVisualDescendants().OfType<Button>().Select(button => AutomationProperties.GetName(button) ?? "").Where(name => name != "Close command palette").ToArray();
        await Assert.That(rows).IsEquivalentTo([collapsed ? "Show sidebar" : "Hide sidebar"]);
        await Assert.That(window.FindControl<TextBlock>(LiveAnnouncer.PoliteName)!.Text).IsEqualTo(rows[0]);
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();

        await Assert.That(window.FindDescendantOfType<CommandPalette>()).IsNull();
        await Assert.That(window.Panes.RailCollapsed).IsEqualTo(!collapsed);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_pointer_moves_the_palette_selection_and_a_click_runs_a_row() => AvaloniaSession.RunOnUiAsync(async () => {
        var opener = new RecordingOpener();
        using var host = new Host(inWindow: true, opener);
        var window = host.Window;
        window.Resources[MainWindow.CommandPaletteResource] = true;
        var modifier = ShortcutLabels.UsesCommandKey ? RawInputModifiers.Meta : RawInputModifiers.Control;
        Button Row(string name) => window.FindDescendantOfType<CommandPalette>()!.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == name);
        Point Middle(Button row) => row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
        void OpenAndFilter(string query) {
            window.KeyPressQwerty(PhysicalKey.P, modifier | RawInputModifiers.Shift);
            Dispatcher.UIThread.RunJobs();
            window.KeyTextInput(query);
            Dispatcher.UIThread.RunJobs();
            // Pointer input is hit-tested against the rendered scene, which headless refreshes on a render tick.
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        OpenAndFilter("help");
        window.MouseMove(Middle(Row("Changelog")));
        await Assert.That(window.FindDescendantOfType<CommandPalette>()!.QueryField.IsFocused).IsTrue();
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        await Assert.That(opener.Opened).IsEquivalentTo([AppMenuBar.ChangelogUrl]);

        OpenAndFilter("help");
        var docs = Middle(Row("Documentation"));
        window.MouseMove(docs);
        window.MouseDown(docs, MouseButton.Left);
        window.MouseUp(docs, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        await Assert.That(window.FindDescendantOfType<CommandPalette>()).IsNull();
        await Assert.That(opener.Opened).IsEquivalentTo([AppMenuBar.ChangelogUrl, AppMenuBar.DocsUrl]);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_tap_of_Alt_opens_the_menu_and_another_closes_it() => AvaloniaSession.RunOnUiAsync(async () => {
        using var host = new Host(inWindow: true);

        host.TapAlt();
        await Assert.That(host.Menu.IsOpen).IsTrue();
        await Assert.That(host.Row("Refresh").IsFocused || host.Rows.Children.OfType<Button>().Any(b => b.IsFocused)).IsTrue();

        host.TapAlt();
        await Assert.That(host.Menu.IsOpen).IsFalse();
    });

    /// Alt+Left steps back; it must not also open the menu when Alt comes up.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_Alt_chord_does_not_open_the_menu() => AvaloniaSession.RunOnUiAsync(async () => {
        using var host = new Host(inWindow: true);

        host.Window.KeyPress(Key.LeftAlt, RawInputModifiers.Alt, PhysicalKey.AltLeft, null);
        host.Window.KeyPress(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
        host.Window.KeyRelease(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
        host.Window.KeyRelease(Key.LeftAlt, RawInputModifiers.None, PhysicalKey.AltLeft, null);
        Dispatcher.UIThread.RunJobs();

        await Assert.That(host.Menu.IsOpen).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_tap_of_Alt_does_nothing_where_the_native_menu_bar_is_drawn() => AvaloniaSession.RunOnUiAsync(async () => {
        using var host = new Host(inWindow: false);

        host.TapAlt();

        await Assert.That(host.Menu.IsOpen).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Escape_closes_the_menu() => AvaloniaSession.RunOnUiAsync(async () => {
        using var host = new Host(inWindow: true);
        host.TapAlt();
        var focused = host.Rows.Children.OfType<Button>().Single(b => b.IsFocused);

        focused.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = focused });
        Dispatcher.UIThread.RunJobs();

        await Assert.That(host.Menu.IsOpen).IsFalse();
    });

    /// One About window per main window: asking again brings it forward rather than stacking another.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task About_opens_one_window() => AvaloniaSession.RunOnUiAsync(async () => {
        var opener = new RecordingOpener();
        using var host = new Host(inWindow: true, opener);

        host.Window.ShowAbout();
        host.Window.ShowAbout();
        Dispatcher.UIThread.RunJobs();

        var opened = host.Window.OwnedWindows.OfType<AboutWindow>().ToArray();
        await Assert.That(opened.Length).IsEqualTo(1);
        await Assert.That(opened[0].FindControl<TextBlock>("AboutVersionText")!.Text).StartsWith("Version ");
        opened[0].FindControl<Button>("AboutChangelogButton")!.Command!.Execute(null);
        await Assert.That(opener.Opened).IsEquivalentTo([AppMenuBar.ChangelogUrl]);
    });

    /// A popup no taller than the screen still reaches the last row: the rows scroll above the version line.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_menu_taller_than_its_room_scrolls_to_the_last_row() => AvaloniaSession.RunOnUiAsync(async () => {
        using var host = new Host(inWindow: true);
        host.Menu.ShowAt(host.MenuButton);
        Dispatcher.UIThread.RunJobs();
        var scroller = (ScrollViewer)host.Rows.Parent!;
        var content = (Grid)host.Menu.Content!;
        content.MaxHeight = 200;
        content.UpdateLayout();

        await Assert.That(scroller.Extent.Height).IsGreaterThan(scroller.Viewport.Height);
        var last = host.Rows.Children.OfType<Button>().Last();
        last.BringIntoView();
        content.UpdateLayout();
        await Assert.That(scroller.Offset.Y).IsGreaterThan(0);
    });
}
