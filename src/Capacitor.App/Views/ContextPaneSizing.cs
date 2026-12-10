using Avalonia.Controls;
using Avalonia.Input;
using Capacitor.App.Services;

namespace Capacitor.App.Views;

/// Sizes a session view's work-context column from its window's <see cref="PaneLayout"/>. Outside a
/// <see cref="MainWindow"/> the column keeps its minimum width and neither button shows, since
/// nothing could bring a hidden pane back. Inside one, a view too narrow for the pane and a chat
/// column hides the pane until it is wide again (<see cref="ContextPaneFit"/>).
public static class ContextPaneSizing {
    public static void Attach(Control view, ColumnDefinition column, Control pane, WorkContextView content,
            GridSplitter splitter, Button showButton) {
        PaneLayout? panes = null;
        MainWindow? subscribed = null;
        var fit = new ContextPaneFit();

        bool InFocusMode() => TopLevel.GetTopLevel(view) is MainWindow { IsInFocusMode: true };

        void Apply() {
            var inFocusMode = InFocusMode();
            var collapsed = inFocusMode || panes is not null && (panes.ContextCollapsed || fit.HidesPane);
            var focusShow = collapsed && (pane.IsKeyboardFocusWithin || splitter.IsFocused);
            var focusHide = !collapsed && showButton.IsFocused;
            column.MinWidth = panes is null ? PaneLayout.ContextMinWidth : 0;
            column.Width = new GridLength(collapsed ? 0 : panes?.ContextWidth ?? PaneLayout.ContextMinWidth);
            pane.IsVisible = !collapsed;
            splitter.IsVisible = !collapsed;
            showButton.IsVisible = collapsed && !inFocusMode;
            content.HideButton.IsVisible = panes is not null;
            view.SetValue(ChatReadingColumn.ContextHiddenProperty, collapsed);
            // Hiding a focused control drops focus, so hand it to the control that stays visible.
            if (focusShow && showButton.IsEffectivelyVisible) showButton.Focus(NavigationMethod.Tab);
            if (focusHide) content.HideButton.Focus(NavigationMethod.Tab);
        }

        void OnChanged(object? sender, EventArgs e) => Apply();

        // Leaving Focus mode, the pane fits the width the session gets back once the rail returns.
        void OnFocusModeChanged(object? sender, EventArgs e) {
            if (sender is MainWindow { IsInFocusMode: false } window) fit.Resize(window.WorkspaceWidthWithRail);
            Apply();
        }

        view.AttachedToVisualTree += (_, _) => {
            subscribed = TopLevel.GetTopLevel(view) as MainWindow;
            panes = subscribed?.Panes;
            if (subscribed is not null) subscribed.FocusModeChanged += OnFocusModeChanged;
            if (panes is not null) panes.Changed += OnChanged;
            // A view kept while another session showed can come back at the width it last had, which raises no
            // SizeChanged, though its fit may be from before Focus mode ended while it was away. Its own bounds
            // may still be from Focus mode, so the fit reads the width the window gives a session now.
            if (subscribed is { IsInFocusMode: false } window) fit.Resize(window.WorkspaceWidthWithRail);
            Apply();
        };
        view.DetachedFromVisualTree += (_, _) => {
            if (panes is not null) panes.Changed -= OnChanged;
            if (subscribed is not null) subscribed.FocusModeChanged -= OnFocusModeChanged;
            panes = null;
            subscribed = null;
        };
        view.SizeChanged += (_, e) => {
            column.MaxWidth = PaneLayout.MaxWidth(e.NewSize.Width, PaneLayout.ContextMinWidth, PaneLayout.SessionMinWidth);
            if (!InFocusMode() && fit.Resize(e.NewSize.Width)) Apply();
        };
        splitter.DragDelta += (_, _) =>
            pane.Opacity = panes is not null && PaneLayout.HidesAt(column.ActualWidth, PaneLayout.ContextMinWidth)
                ? PaneLayout.HidingOpacity
                : 1;
        // Released below the minimum, the pane hides and reopens at the minimum.
        splitter.DragCompleted += (_, _) => {
            pane.Opacity = 1;
            if (panes is null) return;
            var hides = PaneLayout.HidesAt(column.ActualWidth, PaneLayout.ContextMinWidth);
            panes.ContextWidth = hides ? PaneLayout.ContextMinWidth : column.ActualWidth;
            if (hides) panes.ContextCollapsed = true;
        };
        content.HideRequested += (_, _) => {
            fit.Hidden();
            if (panes is not null) panes.ContextCollapsed = true;
        };
        showButton.Click += (_, _) => {
            if (panes is null) return;
            fit.ShowAnyway();
            if (panes.ContextCollapsed) panes.ContextCollapsed = false;
            else Apply();
        };
        Apply();
    }
}
