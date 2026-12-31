using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;
using Lucide.Avalonia;

namespace Capacitor.App.Views;

public partial class MainWindow {
    static KeyModifiers CommandModifier => ShortcutLabels.UsesCommandKey ? KeyModifiers.Meta : KeyModifiers.Control;
    internal static KeyGesture CommandPaletteShortcut { get; } = new(Key.P, CommandModifier | KeyModifiers.Shift);

    CommandPalette? _commandPalette;
    MainWindowViewModel? _commandPaletteOwner;
    Control? _focusBeforeCommandPalette;

    // Setup covers the window until it hands over.
    internal bool CanOpenCommandPalette => Onboarding is null && DataContext is MainWindowViewModel;
    internal event EventHandler? CommandPaletteAvailabilityChanged;

    void BindCommandPalette() {
        DataContextChanged += (_, _) => {
            CloseCommandPalette();
            UpdateCommandPaletteAvailability();
        };
        Closed += (_, _) => CloseCommandPalette();

        AddHandler(KeyDownEvent, OnCommandPaletteKeyDown, RoutingStrategies.Tunnel);
        AddHandler(GettingFocusEvent, (_, e) => {
            if (_commandPalette is { } palette && e.NewFocusedElement is Visual next && !palette.IsVisualAncestorOf(next))
                e.TrySetNewFocusedElement(palette.QueryField);
        }, RoutingStrategies.Tunnel);
    }

    void UpdateCommandPaletteAvailability() {
        if (!CanOpenCommandPalette) CloseCommandPalette();
        CommandPaletteAvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }

    void OnCommandPaletteKeyDown(object? sender, KeyEventArgs e) {
        if (CommandPaletteShortcut.Matches(e) && CanOpenCommandPalette && !TerminalFocus.Has(this)) {
            e.Handled = true;
            if (_commandPalette is null) OpenCommandPalette();
            else CloseCommandPalette();
        } else if (_commandPalette is { } palette) {
            if (e.Key == Key.K && e.KeyModifiers == CommandModifier && ViewModel is { } vm) {
                e.Handled = true;
                CloseCommandPalette();
                var search = (ICommand)vm.OpenSearchCommand;
                if (search.CanExecute(null)) search.Execute(null);
            } else if (e.Key == Key.F6) {
                e.Handled = true;
            } else {
                palette.HandleKey(e);
            }
        }
    }

    internal void OpenCommandPalette() {
        if (!CanOpenCommandPalette || !IsVisible || _commandPalette is not null || ViewModel is not { } vm) return;
        _focusBeforeCommandPalette = FocusManager?.GetFocusedElement() as Control;
        var session = vm.CurrentWorkspace?.TitleEditor.Title is { Length: > 0 } title
            ? new Dictionary<string, string> { [SessionScope] = title } : null;
        var palette = new CommandPalette(CommandPaletteEntries(vm), session) { DataContext = null };
        _commandPalette = palette;
        SetCommandPaletteOpen(true);
        _commandPaletteOwner = vm;
        vm.PropertyChanged += OnCommandPaletteContextChanged;
        palette.Closed += CloseCommandPalette;
        ScaledSurface.Children.Add(palette);
        Dispatcher.UIThread.Post(() => {
            if (ReferenceEquals(_commandPalette, palette)) palette.QueryField.Focus();
        }, DispatcherPriority.Loaded);
    }

    void OnCommandPaletteContextChanged(object? sender, PropertyChangedEventArgs e) {
        if (e.PropertyName is nameof(MainWindowViewModel.CurrentWorkspace) or nameof(MainWindowViewModel.IsSearchOpen))
            CloseCommandPalette();
    }

    void CloseCommandPalette() {
        if (_commandPalette is not { } palette) return;
        _commandPalette = null;
        SetCommandPaletteOpen(false);
        if (_commandPaletteOwner is { } owner) owner.PropertyChanged -= OnCommandPaletteContextChanged;
        _commandPaletteOwner = null;
        palette.Closed -= CloseCommandPalette;
        palette.Dispose();
        ScaledSurface.Children.Remove(palette);
        var previous = _focusBeforeCommandPalette;
        _focusBeforeCommandPalette = null;
        if (previous is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } && TopLevel.GetTopLevel(previous) == this && previous.Focus()) return;
        if (!PaneCycle.Move(this, 1)) Focus();
    }

    const string GeneralScope = "General";
    const string SessionScope = "Session";
    const string AppScope = "App";

    IEnumerable<CommandPaletteEntry> CommandPaletteEntries(MainWindowViewModel vm) {
        var mac = ShortcutLabels.UsesCommandKey;
        yield return new(GeneralScope, "Search sessions", LucideIconKind.Search, vm.OpenSearchCommand, ShortcutLabels.Search);
        yield return new(GeneralScope, "New session", LucideIconKind.Plus, vm.NewSessionCommand, ShortcutLabels.NewSession);
        if (vm.Rail is { } rail) {
            yield return new(GeneralScope, "Next session", LucideIconKind.ArrowDown, rail.OpenNextSessionCommand, mac ? "⌃PgDn" : "Ctrl+PgDn");
            yield return new(GeneralScope, "Previous session", LucideIconKind.ArrowUp, rail.OpenPreviousSessionCommand, mac ? "⌃PgUp" : "Ctrl+PgUp");
        }
        yield return new(GeneralScope, "Back", LucideIconKind.ArrowLeft, vm.GoBackCommand, mac ? "⌘[" : "Alt+Left");
        yield return new(GeneralScope, "Forward", LucideIconKind.ArrowRight, vm.GoForwardCommand, mac ? "⌘]" : "Alt+Right");
        var collapsed = Panes.RailCollapsed;
        yield return new(GeneralScope, collapsed ? "Show sidebar" : "Hide sidebar",
            collapsed ? LucideIconKind.PanelLeftOpen : LucideIconKind.PanelLeftClose,
            new CommandPaletteAction(ToggleRail, () => RailToggleButton.IsEffectivelyVisible), ShortcutLabels.ToggleSidebar);
        yield return new(GeneralScope, IsInFocusMode ? "Exit focus mode" : "Enter focus mode", LucideIconKind.Focus,
            new CommandPaletteAction(ToggleFocusMode, () => CanToggleFocusMode));
        yield return new(GeneralScope, "Refresh", LucideIconKind.RefreshCw, vm.RefreshWorkCommand, RefreshShortcut.Label);

        var workspace = WorkspaceHost.Presenter?.Child;
        if (workspace?.DataContext == vm.CurrentWorkspace && workspace is WorkspaceView or RemoteSessionView) {
            foreach (var (name, label, icon) in SessionPaletteButtons) {
                if (workspace.FindControl<Button>(name) is { Command: { } command } button)
                    yield return new(SessionScope, label, icon, command, Source: button);
            }
        }
        // Taken before the palette takes focus: the chat the reader was in, else the first one showing.
        if (FindTarget() is { } chat) {
            yield return new(SessionScope, "Find in chat", LucideIconKind.Search,
                new CommandPaletteAction(chat.OpenFind, () => Findable(chat)), ShortcutLabels.For("F", mac));
            yield return new(SessionScope, "Show turn outline", LucideIconKind.ListTree,
                new CommandPaletteAction(chat.OpenTurnOutline, () => Findable(chat) && chat.CanOpenTurnOutline), ShortcutLabels.TurnOutline);
        }

        yield return new(AppScope, "Settings", LucideIconKind.Cog, vm.OpenSettingsCommand,
            mac ? "⌘," : OperatingSystem.IsWindows() ? "Ctrl+," : null);
        yield return new(AppScope, "Launch approvals", LucideIconKind.ShieldCheck, vm.OpenLaunchApprovalsCommand);
        yield return new(AppScope, "Documentation", LucideIconKind.CircleQuestionMark, vm.OpenDocsCommand, OpensInBrowser: true);
        yield return new(AppScope, "Changelog", LucideIconKind.ScrollText, vm.OpenChangelogCommand, OpensInBrowser: true);
    }

    static readonly (string Name, string? Label, LucideIconKind Icon)[] SessionPaletteButtons = [
        ("ChatTabButton", "Show chat", LucideIconKind.MessageSquare),
        ("TerminalTabButton", "Show terminal", LucideIconKind.Terminal),
        ("PullRequestTabButton", "Show pull request", LucideIconKind.GitPullRequest),
        ("ArtefactsTabButton", "Show pages", LucideIconKind.FileText),
        ("OpenInWebButton", "Open session in web", LucideIconKind.ExternalLink),
        ("StopButton", null, LucideIconKind.CircleStop),
    ];
}
