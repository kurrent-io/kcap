using System.Globalization;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.Inbox;
using Capacitor.App.ViewModels.Pages.WorkItemPage;

namespace Capacitor.App.Views.Rail;

/// The session rail. DataContext is the window's own MainWindowViewModel, inherited — this view
/// never builds or assigns one.
public partial class SessionRailView : UserControl, IRowDropSurface {
    /// Sentinel tip placed on session rows so the rich tooltip tree is built only on the row the pointer pauses over.
    public static readonly object LazySessionTip = new();

    public SessionRailView() {
        InitializeComponent();
        KeyboardDismissible(RailProjectButton);
        RailProjectButton.Flyout!.Closed += (_, _) => RailModel?.ProjectSearch = "";
        KeyboardDismissible(RailInboxButton);
        KeyboardDismissible(RailHelpButton);
        KeyboardDismissible(RailNewWorkItemButton);
        KeyboardDismissible(RailFilterButton);
        RailKeyboard.Attach(RailGroups, RailWorkItemGroups, RailSessionGroups);
        RailGroups.AddHandler(PointerPressedEvent, OnRowsPointerPressed, RoutingStrategies.Tunnel);
        RailGroups.AddHandler(ToolTip.ToolTipOpeningEvent, OnSessionToolTipOpening);
        _ = new RowMenu(RailGroups, "railRow", row => (row, RailModel) switch {
            (RailSessionViewModel session, { } rail) => rail.MenuFor(session),
            (RailGroupViewModel group, { } rail) => rail.MenuFor(group),
            _ => [],
        });
        _ = new RowDrag(this, RailGroups, RailDragGhost, RailDragGhostSnapshot, "railRow",
            row => row is RailSessionViewModel session && RailModel is { } rail && (rail.ShowsWorkItems || OpenWorkItem is not null)
                ? rail.Picked(session) : null,
            OutlinedTargetAt, OnDragStarted, OnDragEnded, () => RailModel?.ClearMarks(),
            keyOf: row => row is RailSessionViewModel session ? session.Key : row, compactGhostWidth: 320, glides: false);
        AddHandler(KeyDownEvent, OnRailKeyDown, RoutingStrategies.Bubble);
    }

    /// Calls <paramref name="painted"/> once, on the UI thread, with the time the first frame showing a
    /// session row was drawn: a row inside the scrolled viewport of a visible rail. Data alone does not
    /// count: a collapsed rail paints nothing, and folded groups can fill the viewport with every
    /// expanded row below it.
    public void OnFirstSessionsPainted(TimeProvider time, Action<DateTimeOffset> painted) {
        var rowLists = new Dictionary<Control, ItemsControl>();
        RenderedFrame.WhenDrawn(this, () => IsEffectivelyVisible && ShowsSessionRow(rowLists), time, at => {
            rowLists.Clear();
            painted(at);
        });
    }

    // The group's row list is looked up once per container and kept for later layout passes.
    bool ShowsSessionRow(Dictionary<Control, ItemsControl> rowLists) {
        if (RailModel is not { } rail) return false;
        var viewport = new Rect(RailScroll.Viewport);
        foreach (var (list, groups) in new[] { (RailWorkItemGroups, rail.WorkItemGroups), (RailSessionGroups, rail.SessionGroups) }) {
            for (var i = 0; i < groups.Count; i++) {
                if (groups[i] is not { IsExpanded: true, Sessions.Count: > 0 } || list.ContainerFromIndex(i) is not { } group) continue;
                if (!rowLists.TryGetValue(group, out var rows)) {
                    if (group.FindDescendantOfType<ItemsControl>() is not { } found) continue;
                    rowLists[group] = rows = found;
                }
                if (RowInside(rows, viewport)) return true;
            }
        }
        return false;
    }

    // Rows stack top to bottom, so the first whose bottom is below the viewport's top is the only one
    // that can be inside it.
    bool RowInside(ItemsControl rows, Rect viewport) {
        // The container's child, not the container: the row's top margin is inside the container's bounds.
        Rect? Row(int index) => rows.ContainerFromIndex(index) is { } container
            && (container is ContentPresenter { Child: { } child } ? child : container) is var row
            && row.TranslatePoint(default, RailScroll) is { } at
            ? new Rect(at, row.Bounds.Size) : null;
        int low = 0, high = rows.ItemCount - 1, first = -1;
        while (low <= high) {
            var mid = (low + high) / 2;
            if (Row(mid) is not { } rect) return false;
            if (rect.Bottom > viewport.Top) {
                first = mid;
                high = mid - 1;
            } else low = mid + 1;
        }
        return first >= 0 && Row(first) is { Height: > 0 } candidate && candidate.Intersects(viewport);
    }

    static void KeyboardDismissible(Button anchor) {
        if (anchor.Flyout is not Flyout { Content: Control content } flyout) return;

        flyout.Opened += (_, _) => FlyoutKeyboard.FocusFirstItem(content, InputModality.Method());
        content.AddHandler(KeyDownEvent, (_, e) => FlyoutKeyboard.DismissOnEscape(flyout, anchor, e, InputModality.Method()), RoutingStrategies.Bubble);
    }

    SessionRailViewModel? RailModel => (DataContext as MainWindowViewModel)?.Rail;

    string? OpenWorkItem => ((DataContext as MainWindowViewModel)?.Page as WorkItemPageViewModel)?.WorkItemId;

    static IEnumerable<string> SessionIds(IEnumerable<RailSessionViewModel> rows) => rows.Select(row => row.Row.SessionId).OfType<string>();

    // A transition, not an animation: an animation's value drops back to the base value for a frame when it ends.
    readonly Transitions _groupsFadeIn = [new DoubleTransition { Property = OpacityProperty, Duration = Motion.Arrive.Duration, Easing = Motion.Arrive.Easing }];
    SessionRailViewModel? _rail;
    int _projectShows;

    protected override void OnDataContextChanged(EventArgs e) {
        base.OnDataContextChanged(e);
        if (_rail is not null) _rail.ProjectShowing -= OnProjectShowing;
        _rail = RailModel;
        if (_rail is not null) _rail.ProjectShowing += OnProjectShowing;
    }

    // Hidden until ContextIdle, which runs only once the regroup's posted passes have drained.
    void OnProjectShowing() {
        var show = ++_projectShows;
        RailGroups.Transitions = null;
        RailGroups.Opacity = 0;
        Dispatcher.UIThread.Post(() => {
            if (show != _projectShows) return;
            RailGroups.Transitions = _groupsFadeIn;
            RailGroups.Opacity = 1;
        }, DispatcherPriority.ContextIdle);
    }

    void OnSessionRowAttached(object? sender, VisualTreeAttachmentEventArgs e) {
        if (sender is Button { DataContext: RailSessionViewModel row } button && RailModel?.TakeArrival(row.Key) == true)
            _ = Motion.Arrive.RunAsync(button, CancellationToken.None, (OpacityProperty, 0d, 1d));
    }

    void OnSessionToolTipOpening(object? sender, CancelRoutedEventArgs e) {
        if (e.Source is not Control source) return;
        if (RowButtonOf(source) is not { DataContext: RailSessionViewModel row } button) return;
        if (!ReferenceEquals(ToolTip.GetTip(button), LazySessionTip)) return;
        if (Resources["SessionRowTipTemplate"] is IDataTemplate template && template.Build(row) is { } tip)
            ToolTip.SetTip(button, tip);
    }

    static Button? RowButtonOf(object? source) =>
        (source as Visual)?.GetSelfAndVisualAncestors().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("railRow"));

    // Ctrl/Cmd+click marks a row and Shift+click a range, for the row menu to act on together; a plain
    // click opens the row and drops the marks. Tunnelled, and handled, so a marking click never reaches the
    // row's Click or starts a drag. A marked row may be dragged with its marks, so a plain press on one
    // clears them only on release.
    void OnRowsPointerPressed(object? sender, PointerPressedEventArgs e) {
        if (RailModel is not { } rail || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (RowButtonOf(e.Source)?.DataContext is not RailSessionViewModel row) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) rail.ExtendMarks(row);
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)) rail.ToggleMark(row);
        else {
            if (!row.IsMarked) rail.ClearMarks();
            return;
        }
        e.Handled = true;
    }

    void OnDragStarted(object carried) {
        if (carried is not IReadOnlyList<RailSessionViewModel> { Count: > 0 } rows || RailModel is not { } rail) return;
        RailDragGhostCount.IsVisible = rows.Count > 1;
        RailDragGhostCountText.Text = rows.Count.ToString(CultureInfo.InvariantCulture);
        RailDropOut.IsVisible = rail.DropOn(SessionIds(rows), null) is not null && rail.SessionGroups.Count == 0;
    }

    void OnDragEnded() {
        RailDropOut.IsVisible = false;
        Outline(null);
    }

    RowDropTarget? OutlinedTargetAt(object carried, Point at) {
        var target = DropTargetAt(carried, at);
        Outline(target?.Zone == RailDropOut ? null : target?.Zone);
        return target;
    }

    Control? _outlined;

    void Outline(Control? zone) {
        if (zone == _outlined) return;
        _outlined = zone;
        if (zone?.TranslatePoint(default, RailDragLayer) is not { } at) {
            RailDropOutline.IsVisible = false;
            return;
        }
        Canvas.SetLeft(RailDropOutline, at.X);
        Canvas.SetTop(RailDropOutline, at.Y);
        RailDropOutline.Width = zone.Bounds.Width;
        RailDropOutline.Height = zone.Bounds.Height;
        RailDropOutline.IsVisible = true;
    }

    RowDropTarget? IRowDropSurface.TargetAt(object carried, Point at) => OutlinedTargetAt(carried, at);

    void IRowDropSurface.DragLeft() => Outline(null);

    // A session dragged from a work item's page goes only onto a work item; onto its own, it stays in its slice.
    RowDropTarget? DropTargetAt(object carried, Point at) {
        if (RailModel is not { } rail) return null;
        foreach (var visual in (this.InputHitTest(at) as Visual)?.GetSelfAndVisualAncestors() ?? []) {
            if (visual == RailDropOut)
                return carried is IReadOnlyList<RailSessionViewModel> dragged && rail.DropOn(SessionIds(dragged), null) is { } drop
                    ? new(RailDropOut, drop) : null;
            if (visual is Border { DataContext: RailGroupViewModel group } zone && zone.Classes.Contains("railGroup")) {
                var drop = carried switch {
                    IReadOnlyList<RailSessionViewModel> rows => rail.DropOn(SessionIds(rows), group.WorkItemId) ?? (rows.All(group.Sessions.Contains) ? Stay : null),
                    WorkItemPageSession session when group.WorkItemId is { } workItem =>
                        workItem == OpenWorkItem ? Stay : rail.DropOn([session.SessionId], workItem),
                    _ => null,
                };
                return drop is null ? null : new(zone, drop);
            }
        }
        return null;
    }

    // Dropped back on the group they are in, the rows stay.
    static void Stay() { }

    void OnRailKeyDown(object? sender, KeyEventArgs e) {
        if (e.Key != Key.Escape || e.Handled || RailModel is not { HasMarks: true } rail) return;
        rail.ClearMarks();
        e.Handled = true;
    }

    // Under Classic the rail's chrome row is the title bar on this side.
    void OnChromePointerPressed(object? sender, PointerPressedEventArgs e) => WindowChrome.BeginHeaderDrag(this, e);


    // Button.OnClick raises ClickEvent before reading Command, and Flyout.Hide detaches the popup
    // parent and clears inherited DataContext on its rows, so capture and run Command here.
    void OnHelpFlyoutItemClick(object? sender, RoutedEventArgs e) => RunFlyoutItem(RailHelpButton, sender, e);

    InboxBellViewModel? _openInbox;

    TopLevel? _window;

    // The panel caps at 70% of the window, as the web panel does of the viewport; past that its list scrolls.
    // The cap follows every resize: one taken when the panel opens holds a shrunk window's panel past its edges.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this);
        if (_window is null) return;
        _window.SizeChanged += OnWindowSizeChanged;
        RailInboxPanel.MaxHeight = _window.Bounds.Height * 0.7;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        if (_window is not null) _window.SizeChanged -= OnWindowSizeChanged;
        _window = null;
        base.OnDetachedFromVisualTree(e);
    }

    void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e) => RailInboxPanel.MaxHeight = e.NewSize.Height * 0.7;

    void OnInboxFlyoutOpened(object? sender, EventArgs e) {
        if (RailInboxButton.DataContext is not InboxBellViewModel bell) return;
        _openInbox = bell;
        bell.PropertyChanged += OnInboxPropertyChanged;
        bell.IsOpen = true;
    }

    void OnInboxFlyoutClosed(object? sender, EventArgs e) {
        if (_openInbox is not { } bell) return;
        _openInbox = null;
        bell.PropertyChanged -= OnInboxPropertyChanged;
        bell.IsOpen = false;
    }

    // Following a link or opening settings closes the panel from the view model.
    void OnInboxPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) {
        if (e.PropertyName == nameof(InboxBellViewModel.IsOpen) && sender is InboxBellViewModel { IsOpen: false }) RailInboxButton.Flyout?.Hide();
    }

    // Clearing a filter hides the button that did it; the filter trigger is there either way.
    void OnFilterRemoved(object? sender, RoutedEventArgs e) =>
        Dispatcher.UIThread.Post(() => {
            if (sender is InputElement { IsEffectivelyVisible: false }) RailFilterButton.Focus(InputModality.Method());
        });

    // Reset hides itself once the defaults are back; keyboard focus stays in the open panel.
    void OnResetFiltersClick(object? sender, RoutedEventArgs e) =>
        Dispatcher.UIThread.Post(() => {
            if (!RailResetFiltersButton.IsEffectivelyVisible) FlyoutKeyboard.FocusFirstItem(RailFilterScroll, InputModality.Method());
        });

    const double FilterFlyoutGap = 8;

    // Past the rail's edge, so the sessions stay visible while filtering.
    void OnFilterFlyoutOpening(object? sender, EventArgs e) {
        if (sender is not Flyout flyout) return;
        var buttonRight = RailFilterButton.TranslatePoint(new Point(RailFilterButton.Bounds.Width, 0), this);
        flyout.HorizontalOffset = (buttonRight is { } at ? Math.Max(0, Bounds.Width - at.X) : 0) + FilterFlyoutGap;
    }

    void OnFilterFlyoutOpened(object? sender, EventArgs e) {
        if (TopLevel.GetTopLevel(this) is { } top) RailFilterScroll.MaxHeight = Math.Max(180, top.Bounds.Height - 96);
    }

    // An automation Select() checks a radio without running its Command; a pointer click runs both, and the setting is idempotent.
    void OnFilterChoiceChecked(object? sender, RoutedEventArgs e) {
        if (sender is RadioButton { IsChecked: true, Command: { } command } choice && command.CanExecute(choice.CommandParameter))
            command.Execute(choice.CommandParameter);
    }

    void OnProjectPickerItemClick(object? sender, RoutedEventArgs e) => RunFlyoutItem(RailProjectButton, sender, e);

    void OnCreateWorkItemClick(object? sender, RoutedEventArgs e) => RunFlyoutItem(RailNewWorkItemButton, sender, e);

    async void OnNewWorkItemDirectoryClick(object? sender, RoutedEventArgs e) {
        if (RailModel is not { } rail || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        try {
            var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose the main chat's working directory" });
            if (folders is [{ } folder] && folder.TryGetLocalPath() is { } path) rail.NewWorkItemDirectory = path;
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: the folder picker failed: {ex.Message}");
        }
        ReopenFlyoutClosedByPicker();
    }

    void ReopenFlyoutClosedByPicker() {
        if (RailNewWorkItemButton.Flyout is { IsOpen: false } flyout) flyout.ShowAt(RailNewWorkItemButton);
    }

    void OnNewWorkItemTitleKeyDown(object? sender, KeyEventArgs e) {
        if (e.Key == Key.Enter) RunFlyoutItem(RailNewWorkItemButton, RailCreateWorkItemButton, e);
    }

    static void RunFlyoutItem(Button anchor, object? sender, RoutedEventArgs e) {
        if (sender is not Button { Command: { } command, CommandParameter: var parameter }
            || !command.CanExecute(parameter)) return;
        anchor.Flyout?.Hide();
        command.Execute(parameter);
        e.Handled = true;
    }
}
