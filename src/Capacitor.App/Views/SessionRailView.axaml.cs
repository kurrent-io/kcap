using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.Inbox;

namespace Capacitor.App.Views;

/// The session rail. DataContext is the window's own MainWindowViewModel, inherited — this view
/// never builds or assigns one.
public partial class SessionRailView : UserControl {
    bool _wasSimplified;

    public SessionRailView() {
        InitializeComponent();
        foreach (var anchor in new[] { RailInboxButton, RailHelpButton, RailGroupButton, RailSortButton, RailHarnessButton, SimplifiedFilterButton })
            KeyboardDismissible(anchor);
        RailKeyboard.Attach(RailGroups);
        Classes.CollectionChanged += (_, _) => OnClassesChanged();
    }

    void OnClassesChanged() {
        var simplified = Classes.Contains("simplified");
        if (simplified == _wasSimplified) return;
        _wasSimplified = simplified;

        var focused = TopLevel.GetTopLevel(this)?.FocusManager.GetFocusedElement() as Visual;
        if (simplified) {
            var hadHeaderFocus = Within(focused, LegacyRailHeader, RailGroupButton, RailSortButton, RailHarnessButton);
            foreach (var btn in new[] { RailGroupButton, RailSortButton, RailHarnessButton })
                btn.Flyout?.Hide();
            if (hadHeaderFocus) {
                var target = ReferenceEquals(focused, RailNewSessionButton) ? SimplifiedNewSessionButton
                    : ReferenceEquals(focused, RailSearchButton) ? SimplifiedSearchButton
                    : SimplifiedFilterButton;
                Avalonia.Threading.Dispatcher.UIThread.Post(() => target.Focus(InputModality.Method()));
            }
        } else {
            var hadHeaderFocus = Within(focused, SimplifiedRailHeader, SimplifiedFilterButton);
            SimplifiedFilterButton.Flyout?.Hide();
            if (hadHeaderFocus) {
                var target = ReferenceEquals(focused, SimplifiedNewSessionButton) ? RailNewSessionButton
                    : ReferenceEquals(focused, SimplifiedSearchButton) ? RailSearchButton
                    : RailFilterButton;
                Avalonia.Threading.Dispatcher.UIThread.Post(() => target.Focus(InputModality.Method()));
            }
        }
    }

    // An open menu's content sits in its own popup, outside the header's visual tree.
    static bool Within(Visual? focused, Visual header, params Button[] menuAnchors) =>
        focused?.GetSelfAndVisualAncestors() is { } ancestors
        && (ancestors.Contains(header)
            || menuAnchors.Any(a => a.Flyout is Flyout { IsOpen: true, Content: Visual menu } && ancestors.Contains(menu)));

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
        if (DataContext is not MainWindowViewModel { Rail: { } rail }) return false;
        var viewport = new Rect(RailScroll.Viewport);
        for (var i = 0; i < rail.Groups.Count; i++) {
            if (rail.Groups[i] is not { IsExpanded: true, Sessions.Count: > 0 } || RailGroups.ContainerFromIndex(i) is not { } group) continue;
            if (!rowLists.TryGetValue(group, out var rows)) {
                if (group.FindDescendantOfType<ItemsControl>() is not { } found) continue;
                rowLists[group] = rows = found;
            }
            if (RowInside(rows, viewport)) return true;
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

    // A pointer-opened flyout leaves focus on its button, outside the popup, where Escape never reaches it.
    // The first item takes focus either way, but shows the keyboard ring only when a key opened it.
    static void KeyboardDismissible(Button anchor) {
        if (anchor.Flyout is not Flyout { Content: Control content } flyout) return;

        flyout.Opened += (_, _) => content.GetLogicalDescendants().OfType<InputElement>()
            .FirstOrDefault(c => c is Button or RadioButton or CheckBox && c is { Focusable: true, IsEffectivelyVisible: true, IsEffectivelyEnabled: true })
            ?.Focus(InputModality.Method());
        content.AddHandler(KeyDownEvent, (_, e) => {
            if (e.Key != Key.Escape || e.Handled) return;
            e.Handled = true;
            flyout.Hide();
            anchor.Focus(InputModality.Method());
        }, RoutingStrategies.Bubble);
    }

    const double SimplifiedFilterFlyoutGap = 8;

    // Anchored to the button's right edge, the flyout would still cover the strip of rail beyond
    // the button; shift it past the rail's own right edge. The offset is in window units, which the
    // text-size setting does not scale, so both edges are measured there.
    void OnSimplifiedFilterFlyoutOpening(object? sender, EventArgs e) {
        if (sender is not Flyout flyout || TopLevel.GetTopLevel(this) is not { } top) return;
        var buttonRight = SimplifiedFilterButton.TranslatePoint(new Point(SimplifiedFilterButton.Bounds.Width, 0), top);
        var railRight = this.TranslatePoint(new Point(Bounds.Width, 0), top);
        flyout.HorizontalOffset = (railRight is { } r && buttonRight is { } b ? Math.Max(0, r.X - b.X) : 0) + SimplifiedFilterFlyoutGap;
        CapSimplifiedFilterHeight(top.Bounds.Height);
    }

    // The pane's content is magnified with the window's, so the room it has shrinks by the same factor.
    void CapSimplifiedFilterHeight(double windowHeight) {
        var scale = TopLevel.GetTopLevel(this) is { } top && this.TransformToVisual(top) is { M22: > 0 } transform ? transform.M22 : 1;
        SimplifiedFilterScroll.MaxHeight = Math.Max(180, (windowHeight - 96) / scale);
    }

    void OnSimplifiedFilterFlyoutOpened(object? sender, EventArgs e) =>
        SimplifiedFilterButton.Classes.Set("active", true);

    void OnSimplifiedFilterFlyoutClosed(object? sender, EventArgs e) =>
        SimplifiedFilterButton.Classes.Set("active", false);

    // Reset hides itself once defaults are restored; keep keyboard focus inside the open flyout.
    void OnSimplifiedFilterResetClick(object? sender, RoutedEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => {
            if (SimplifiedResetFiltersButton.IsEffectivelyVisible) return;
            SimplifiedFilterScroll.GetLogicalDescendants().OfType<InputElement>()
                .FirstOrDefault(c => !ReferenceEquals(c, SimplifiedResetFiltersButton)
                    && c is Button or RadioButton or CheckBox
                    && c is { Focusable: true, IsEffectivelyVisible: true, IsEffectivelyEnabled: true })
                ?.Focus(InputModality.Method());
        });

    // Clearing an active filter pill removes that pill; return focus to the filter trigger when needed.
    void OnSimplifiedFilterPillClick(object? sender, RoutedEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => {
            if (sender is InputElement { IsEffectivelyVisible: false })
                SimplifiedFilterButton.Focus(InputModality.Method());
        });

    // Clearing hides this button whether or not rows come back; the filter trigger is there either way.
    void OnClearFiltersClick(object? sender, RoutedEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => {
            if (sender is InputElement { IsEffectivelyVisible: false })
                (Classes.Contains("simplified") ? SimplifiedFilterButton : RailFilterButton).Focus(InputModality.Method());
        });

    // An automation Select() checks a radio without running its Command; a pointer click runs both, and the setting is idempotent.
    void OnSimplifiedChoiceChecked(object? sender, RoutedEventArgs e) {
        if (sender is RadioButton { IsChecked: true, Command: { } command } choice && command.CanExecute(choice.CommandParameter))
            command.Execute(choice.CommandParameter);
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

    void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e) {
        RailInboxPanel.MaxHeight = e.NewSize.Height * 0.7;
        if (SimplifiedFilterButton.Flyout is { IsOpen: true }) CapSimplifiedFilterHeight(e.NewSize.Height);
    }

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
    void OnInboxPropertyChanged(object? sender, PropertyChangedEventArgs e) {
        if (e.PropertyName == nameof(InboxBellViewModel.IsOpen) && sender is InboxBellViewModel { IsOpen: false }) RailInboxButton.Flyout?.Hide();
    }

    void OnGroupPickerItemClick(object? sender, RoutedEventArgs e) => RunFlyoutItem(RailGroupButton, sender, e);

    void OnSortPickerItemClick(object? sender, RoutedEventArgs e) => RunFlyoutItem(RailSortButton, sender, e);

    static void RunFlyoutItem(Button anchor, object? sender, RoutedEventArgs e) {
        if (sender is not Button { Command: { } command, CommandParameter: var parameter }
            || !command.CanExecute(parameter)) return;
        anchor.Flyout?.Hide();
        command.Execute(parameter);
        e.Handled = true;
    }

    void OnPullRequestClick(object? sender, RoutedEventArgs e) {
        if (sender is not Button { DataContext: RailSessionViewModel { HasMultiplePullRequests: true, PullRequest: { } summary } vm } anchor)
            return;

        var rows = new StackPanel { Spacing = 2, Margin = new Thickness(6) };
        var flyout = new Flyout {
            Placement = PlacementMode.BottomEdgeAlignedRight, VerticalOffset = 6,
            Content = new ScrollViewer { Content = rows, MaxHeight = 400, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
        };
        flyout.FlyoutPresenterClasses.Add("kcapPanel");
        flyout.FlyoutPresenterClasses.Add("sidePaneFlyout");
        foreach (var item in summary.MenuItems) {
            var body = new StackPanel { Spacing = 3 };
            body.Children.Add(new TextBlock {
                Text = item.Label, FontSize = TypeScale.Body, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = (IBrush)this.FindResource("KcapTextBrush")!,
            });
            body.Children.Add(new TextBlock {
                Text = item.Detail, FontSize = TypeScale.Small, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = (IBrush)this.FindResource("KcapMutedBrush")!,
            });
            var option = new Button {
                Content = body, DataContext = item, MinWidth = 240, MaxWidth = 360, Padding = new Thickness(10, 8),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            option.Classes.Add("kcapGhost");
            AutomationProperties.SetName(option, $"Open {item.Detail}: {item.Label}");
            StructuredTooltip.SetModel(option, item.PickerTip);
            option.Click += (_, _) => {
                flyout.Hide();
                vm.OpenPullRequestChoiceCommand.Execute(item).Subscribe();
            };
            rows.Children.Add(option);
        }
        // Close when the access-aware summary changes, including expiry or removal.
        PropertyChangedEventHandler changed = (_, args) => {
            if (args.PropertyName == nameof(RailSessionViewModel.PullRequest)) flyout.Hide();
        };
        vm.PropertyChanged += changed;
        flyout.Closed += (_, _) => vm.PropertyChanged -= changed;
        flyout.Opened += (_, _) => rows.Children.OfType<Button>().FirstOrDefault()?.Focus();
        FlyoutBase.SetAttachedFlyout(anchor, flyout);
        flyout.ShowAt(anchor);
        e.Handled = true;
    }
}
