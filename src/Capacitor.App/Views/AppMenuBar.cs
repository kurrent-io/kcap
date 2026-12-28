using Avalonia.Controls;
using Avalonia.Input;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.Commands;
using Capacitor.App.Platform.Mac;

namespace Capacitor.App.Views;

/// The Window and Help menus. Every window carries its own copy: on macOS Avalonia makes the key
/// window's menu the menu bar, and a menu set only on the Application loses its order there. Off
/// macOS <see cref="AppMenuFlyout"/> draws them in the main window, where the OS caption buttons and
/// taskbar already minimize, maximize and switch windows, so those items are left out.
public sealed class AppMenuBar(IUrlOpener opener, Func<IReadOnlyList<Window>> windows, Func<Action?> showMainWindow, bool? inWindow = null) {
    public const string DocsUrl = "https://www.kurrent.io/docs/capacitor/";
    public const string ChangelogUrl = "https://github.com/kurrent-io/kcap-cli/releases";

    const string WindowMenuTitle = "Window";
    const string HelpMenuTitle = "Help";

    readonly bool _inWindow = inWindow ?? !OperatingSystem.IsMacOS();
    Action<FeedbackCategory>? _openFeedback;
    Action? _showLaunchApprovals;
    readonly List<NativeMenuItem> _launchApprovalItems = [];

    public void SetLaunchApprovalsAction(Action? show) {
        _showLaunchApprovals = show;
        foreach (var item in _launchApprovalItems) item.IsEnabled = show is not null;
    }
    readonly List<ReportItems> _reportItems = [];

    public void SetFeedbackAction(Action<FeedbackCategory>? open) {
        _openFeedback = open;
        foreach (var items in _reportItems) {
            items.Bug.IsEnabled = open is not null;
            items.Feedback.IsEnabled = open is not null;
        }
    }

    /// Once per process: the class handler cannot be removed.
    public void Install() => Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => Attach(window));

    public void Attach(Window window) {
        // Opened fires again each time a hidden window is shown, as the main window is from the tray.
        if (NativeMenu.GetMenu(window) is not null) return;

        NativeMenu.SetMenu(window, Build(window));
        // Avalonia swaps the main menu to the key window's own, so a window's copies go to AppKit the
        // first time it becomes key, and again only if Avalonia rebuilds the native menu.
        window.Activated += (_, _) => AppKitMenus.Adopt(WindowMenuTitle, HelpMenuTitle);
    }

    public NativeMenu Build(Window window) => new() {
        new NativeMenuItem(WindowMenuTitle) { Menu = BuildWindowMenu(window) },
        new NativeMenuItem(HelpMenuTitle) { Menu = BuildHelpMenu(window) },
    };

    NativeMenu BuildWindowMenu(Window window) => _inWindow ? BuildInWindowMenu(window) : BuildMacWindowMenu(window);

    NativeMenu BuildMacWindowMenu(Window window) {
        var menu = new NativeMenu {
            Item("Minimize", () => window.WindowState = WindowState.Minimized, new KeyGesture(Key.M, KeyModifiers.Meta)),
            Item("Zoom", () => Toggle(window, WindowState.Maximized), enabled: window.CanResize),
            // A fixed label: renaming an exported item makes Avalonia rebuild the native menu, which
            // would drop the AppKit registration until the window next becomes key.
            Item("Toggle Full Screen", () => Toggle(window, WindowState.FullScreen),
                new KeyGesture(Key.F, KeyModifiers.Control | KeyModifiers.Meta), window.CanResize),
        };
        AddNavigation(menu, window, new KeyGesture(Key.K, KeyModifiers.Meta));
        menu.Add(new NativeMenuItemSeparator());

        if (showMainWindow() is { } show) {
            menu.Add(Item("kcap", show));
        }

        menu.Add(LaunchApprovalsItem(window));
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(Item("Bring All to Front", () => BringAllToFront(window)));
        return menu;
    }

    // Each gesture shown here is one the main window binds on that platform.
    NativeMenu BuildInWindowMenu(Window window) {
        var menu = new NativeMenu();
        AddNavigation(menu, window, new KeyGesture(Key.K, KeyModifiers.Control));
        if (menu.Items.Count > 0) menu.Add(new NativeMenuItemSeparator());
        var fullScreen = window is MainWindow main
            ? Item("Toggle Full Screen", main.ToggleFullScreen, OperatingSystem.IsWindows() ? new KeyGesture(Key.F11) : null)
            : Item("Toggle Full Screen", () => Toggle(window, WindowState.FullScreen), enabled: window.CanResize);
        menu.Add(fullScreen);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(LaunchApprovalsItem(window));
        return menu;
    }

    static void AddNavigation(NativeMenu menu, Window window, KeyGesture search) {
        if (RefreshItem(window) is { } refresh) menu.Add(refresh);
        if (MainWindowItem(window, "Search Sessions…", search, vm => vm.OpenSearchCommand) is { } found) menu.Add(found);
        if (window is MainWindow main) {
            menu.Add(CommandPaletteItem(main));
            menu.Add(FocusModeItem(main));
        }
        if (MainWindowItem(window, "Back", HistoryShortcuts.Back, vm => vm.GoBackCommand) is { } back) menu.Add(back);
        if (MainWindowItem(window, "Forward", HistoryShortcuts.Forward, vm => vm.GoForwardCommand) is { } forward) menu.Add(forward);
    }

    static NativeMenuItem CommandPaletteItem(MainWindow window) {
        // The native menu key equivalent would bypass the terminal's key handler on macOS.
        var item = Item("Command Palette…", window.OpenCommandPalette,
            ShortcutLabels.UsesCommandKey ? null : MainWindow.CommandPaletteShortcut);
        void Apply() => item.IsEnabled = item.IsVisible = window.CanOpenCommandPalette;
        Apply();
        window.CommandPaletteAvailabilityChanged += (_, _) => Apply();
        return item;
    }

    static NativeMenuItem FocusModeItem(MainWindow window) {
        var item = Item("Toggle Focus Mode", window.ToggleFocusMode);
        void Apply() => item.IsEnabled = window.CanToggleFocusMode;
        Apply();
        window.FocusModeAvailabilityChanged += (_, _) => Apply();
        return item;
    }

    NativeMenuItem LaunchApprovalsItem(Window window) {
        var approvals = Item("Launch approvals…", () => _showLaunchApprovals?.Invoke(), enabled: _showLaunchApprovals is not null);
        _launchApprovalItems.Add(approvals);
        window.Closed += (_, _) => _launchApprovalItems.Remove(approvals);
        return approvals;
    }

    NativeMenu BuildHelpMenu(Window window) {
        // Resolved at click time: an item enabled by a later SetFeedbackAction must invoke that action.
        var bug      = Item("Report a Bug…",  () => _openFeedback?.Invoke(FeedbackCategory.Bug),      enabled: _openFeedback is not null);
        var feedback = Item("Send Feedback…", () => _openFeedback?.Invoke(FeedbackCategory.Feedback), enabled: _openFeedback is not null);
        var items    = new ReportItems(bug, feedback);
        _reportItems.Add(items);
        window.Closed += (_, _) => _reportItems.Remove(items);

        return new NativeMenu {
            Item("kcap Documentation", () => LinkPolicy.Open(opener, DocsUrl)),
            Item("Changelog", () => LinkPolicy.Open(opener, ChangelogUrl)),
            new NativeMenuItemSeparator(),
            bug,
            feedback,
        };
    }

    static void Toggle(Window window, WindowState state) =>
        window.WindowState = window.WindowState == state ? WindowState.Normal : state;

    void BringAllToFront(Window invoking) {
        foreach (var window in windows()) {
            if (window != invoking && window.IsVisible && window.WindowState != WindowState.Minimized) window.Activate();
        }

        invoking.Activate();
    }

    static NativeMenuItem? RefreshItem(Window window) {
        if (window is not MainWindow main) return null;
        var item = new NativeMenuItem("Refresh") { Gesture = RefreshShortcut.Primary, IsEnabled = false };
        void Apply() {
            item.Command = (main.DataContext as MainWindowViewModel)?.RefreshWorkCommand;
            if (item.Command is null) item.IsEnabled = false;
        }
        Apply();
        main.DataContextChanged += (_, _) => Apply();
        return item;
    }

    static NativeMenuItem? MainWindowItem(Window window, string header, KeyGesture gesture, Func<MainWindowViewModel, System.Windows.Input.ICommand> pick) {
        if (window is not MainWindow main) return null;
        var item = new NativeMenuItem(header) { Gesture = gesture, IsEnabled = false };
        void Apply() {
            item.Command = main.DataContext is MainWindowViewModel vm ? pick(vm) : null;
            if (item.Command is null) item.IsEnabled = false;
        }
        Apply();
        main.DataContextChanged += (_, _) => Apply();
        return item;
    }

    static NativeMenuItem Item(string header, Action action, KeyGesture? gesture = null, bool enabled = true) {
        var item = new NativeMenuItem(header) { Gesture = gesture, IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }
}
