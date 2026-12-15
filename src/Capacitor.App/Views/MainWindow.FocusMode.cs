using System.Reactive.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;
using Lucide.Avalonia;

namespace Capacitor.App.Views;

/// Focus mode hides the rail and the work context for reading a session, without touching the saved
/// pane layout, widens the chat's reading column and puts keyboard focus in the chat. An Exit Focus
/// button takes the rail toggle's place, stays in the F6 pane cycle and carries the rail's attention.
public partial class MainWindow {
    Button? _focusModeExit;
    Control? _focusBeforeMenuPress;
    Control? _focusBeforeFocusMode;
    ISessionWorkspace? _workspaceBeforeFocusMode;

    internal bool IsInFocusMode => _focusModeExit is not null;
    internal bool CanToggleFocusMode => Onboarding is null &&
        (IsInFocusMode || ViewModel is { CurrentWorkspace: not null, IsSearchOpen: false });
    internal event EventHandler? FocusModeAvailabilityChanged;
    internal event EventHandler? FocusModeChanged;
    internal double WorkspaceWidthWithRail => SessionsSurface.Bounds.Width -
        (Panes.RailCollapsed ? 0 : Math.Min(Panes.RailWidth, RailColumn.MaxWidth));

    void BindFocusMode() {
        var context = Observable.Switch(this.WhenAnyValue(window => window.ViewModel)
            .Select(vm => vm is null
                ? Observable.Return(false)
                : vm.WhenAnyValue(x => x.CurrentWorkspace, x => x.IsSearchOpen, (workspace, search) => workspace is not null && !search)))
            .Subscribe(_ => UpdateFocusModeAvailability());
        Closed += (_, _) => context.Dispose();
        KeepFocusAcrossMenus();
    }

    // Pressing the menu button focuses it before its menu opens, and opening the command palette focuses its
    // query. The menu hands focus back to where it was before the press rather than to its own button, and a
    // text box focus leaves keeps its selection, so an item such as Toggle Focus Mode finds both as they were.
    // Once that box has lost focus, its selection stays.
    void KeepFocusAcrossMenus() =>
        AddHandler(LosingFocusEvent, (_, e) => {
            if (e.NewFocusedElement is not Visual next || e.Source is not Control from) return;
            var menuPress = ReferenceEquals(next, AppMenuButton) && e.NavigationMethod == NavigationMethod.Pointer;
            if (menuPress) _focusBeforeMenuPress = from;
            if (from is not TextBox editor || (!menuPress && next.FindAncestorOfType<CommandPalette>(includeSelf: true) is null)) return;
            var kept = editor.SetValue(TextBox.ClearSelectionOnLostFocusProperty, false, BindingPriority.Animation);
            Dispatcher.UIThread.Post(() => kept?.Dispose());
        }, RoutingStrategies.Bubble, handledEventsToo: true);

    void UpdateFocusModeAvailability() {
        if (IsInFocusMode && (Onboarding is not null || ViewModel?.CurrentWorkspace is null)) ExitFocusMode();
        FocusModeAvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void ToggleFocusMode() {
        if (!CanToggleFocusMode || !IsVisible) return;
        CloseCommandPalette();
        if (IsInFocusMode) ExitFocusMode();
        else EnterFocusMode();
    }

    void EnterFocusMode() {
        _focusBeforeFocusMode = FocusManager.GetFocusedElement() as Control;
        _workspaceBeforeFocusMode = ViewModel?.CurrentWorkspace;
        var slot = (Panel)RailToggleButton.Parent!;
        var exit = _focusModeExit = CreateFocusModeExit();
        slot.Children.Insert(0, exit);
        RailToggleButton.IsVisible = false;
        ApplyFocusMode();
        // After layout, so the chat is measured at its new width and the composer is visible.
        Dispatcher.UIThread.Post(() => {
            if (!ReferenceEquals(_focusModeExit, exit) || _commandPalette is not null) return;
            if (VisibleChat() is { } chat && chat.FocusChat()) return;
            if (_focusBeforeFocusMode is not { IsEffectivelyVisible: true }) exit.Focus();
        }, DispatcherPriority.Loaded);
    }

    /// The chat of the session on screen, when it is showing its chat rather than another tab.
    ChatTabView? VisibleChat() =>
        ContentPane.GetVisualDescendants().OfType<ChatTabView>().FirstOrDefault(chat => chat.IsEffectivelyVisible);

    Button CreateFocusModeExit() {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(new AppIcon { Kind = LucideIconKind.PanelLeftOpen, Size = 16 });
        content.Children.Add(new TextBlock { Text = "Exit Focus", VerticalAlignment = VerticalAlignment.Center });
        var exit = new Button {
            Content = content, MinHeight = RailClearance.ButtonSize, Padding = RailToggleButton.Padding,
            Margin = RailToggleButton.Margin,
        };
        exit.Classes.Add("kcapGhost");
        AutomationProperties.SetLandmarkType(exit, AutomationLandmarkType.Navigation);
        exit.Click += (_, _) => ExitFocusMode();
        return exit;
    }

    void ExitFocusMode() {
        if (_focusModeExit is not { } exit) return;
        var workspace = ViewModel?.CurrentWorkspace;
        var previous = ReferenceEquals(workspace, _workspaceBeforeFocusMode) ? _focusBeforeFocusMode : null;
        var current = FocusManager.GetFocusedElement() as Control;
        var exitHadFocus = exit.IsFocused;
        _focusBeforeFocusMode = null;
        _workspaceBeforeFocusMode = null;
        _focusModeExit = null;
        ((Panel)RailToggleButton.Parent!).Children.Remove(exit);
        RailToggleButton.IsVisible = true;
        ApplyFocusMode();

        // The inspector fits again after the rail has taken its share of the current width.
        Dispatcher.UIThread.Post(() => {
            if (IsInFocusMode || !IsVisible || Onboarding is not null || _commandPalette is not null) return;
            if (!ReferenceEquals(workspace, ViewModel?.CurrentWorkspace)) return;
            // Focus still in the chat stays there; focus on the removed button goes back to where it was.
            if (!exitHadFocus && current is { IsEffectivelyVisible: true, IsFocused: true }) return;
            RestoreWorkspaceFocus(previous is { IsEffectivelyVisible: true } ? previous : current);
        }, DispatcherPriority.Loaded);
    }

    void RestoreWorkspaceFocus(Control? previous) {
        if (previous is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true }
            && GetTopLevel(previous) == this && previous.Focus(InputModality.Method())) return;
        if (!PaneCycle.Move(this, 1)) Focus();
    }

    void ApplyFocusMode() {
        Classes.Set("focusMode", IsInFocusMode);
        ApplyRail();
        FocusModeChanged?.Invoke(this, EventArgs.Empty);
        FocusModeAvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }
}
