using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Views;

public partial class ChatTabView {
    internal const string TurnNavigatorResource = "KcapTurnNavigator";
    static readonly StyledProperty<bool> TurnNavigatorEnabledProperty =
        AvaloniaProperty.Register<ChatTabView, bool>("TurnNavigatorEnabled");
    const int NavigatorZIndex = 1;
    ChatTurnNavigator? _turnNavigator;

    static ChatTabView() =>
        TurnNavigatorEnabledProperty.Changed.AddClassHandler<ChatTabView>((view, _) => view.ObserveTurnNavigator());

    internal ItemsControl NavigatorTranscript => ChatItems;
    internal ChatVirtualizingPanel? NavigatorPanel => ChatItems.ItemsPanelRoot as ChatVirtualizingPanel;

    /// The top of the reading area, where a jump places the row it reveals.
    internal double NavigatorReadingLine => _effectiveTopInset + RevealGap + 1;

    void ObserveTurnNavigator() {
        var chat = GetValue(TurnNavigatorEnabledProperty) && this.IsAttachedToVisualTree() ? DataContext as ChatTabViewModel : null;
        if (!ReferenceEquals(_turnNavigator?.Chat, chat)) RemoveTurnNavigator(restoreFocus: true);
        if (_turnNavigator is not null || chat is null || _scroll is not { } scroll || ChatItems.Parent is not Grid grid) return;
        var navigator = _turnNavigator = new ChatTurnNavigator();
        Grid.SetRow(navigator, Grid.GetRow(ChatItems));
        navigator.ZIndex = NavigatorZIndex;
        grid.Children.Insert(grid.Children.IndexOf(FindBar), navigator);
        // The gutter is the navigator's from the start, before it has turns to show: the transcript column, and
        // the composer sized to it, would otherwise narrow under the reader once they load. The composer keeps
        // the same inset, so it stays centred under the column rather than the whole pane.
        ChatItems.Margin = new Thickness(0, 0, ChatTurnNavigator.ReservedWidth, 0);
        ComposerColumn.Margin = new Thickness(0, 0, ChatTurnNavigator.ReservedWidth, 0);
        PlaceFloatingControls();
        navigator.Start(this, chat, scroll);
    }

    void RemoveTurnNavigator(bool restoreFocus) {
        if (_turnNavigator is not { } navigator) return;
        _turnNavigator = null;
        if (restoreFocus && navigator.HasFocus) FocusAfterNavigator();
        navigator.Stop();
        (navigator.Parent as Grid)?.Children.Remove(navigator);
        ChatItems.ClearValue(MarginProperty);
        ComposerColumn.ClearValue(MarginProperty);
        PlaceFloatingControls();
        ShowNavigator(false);
    }

    internal bool CanOpenTurnOutline => _turnNavigator is { IsVisible: true };

    /// Opens the turn navigator's outline when the navigator is showing.
    public void OpenTurnOutline() {
        if (_turnNavigator is { IsVisible: true } navigator) navigator.OpenOutline();
    }

    internal void ShowNavigator(bool shown) {
        // The map's viewport pill is the thumb, so the native bar would only repeat it.
        if (shown) _scroll?.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        else _scroll?.ClearValue(ScrollViewer.VerticalScrollBarVisibilityProperty);
        RefreshJumpToLatest();
    }

    internal void JumpToLatestFromNavigator() => OnJumpToLatest(this, new RoutedEventArgs());

    // The navigator's capsule ends in the jump to the latest output, in place of the floating button.
    Button? NavigatorLatest => _turnNavigator is { IsVisible: true } navigator ? navigator.Latest : null;

    // These float over the reading area, which the navigator's gutter narrows while it is on. The
    // navigator itself stays clear of the glass header and composer, as the reading area does.
    void PlaceFloatingControls() {
        var gutter = _turnNavigator is not null ? ChatTurnNavigator.ReservedWidth : 0;
        FindBar.Margin = new Thickness(0, 10 + _effectiveTopInset, gutter > 0 ? gutter + ChatTurnNavigator.GutterInset : 22, 0);
        JumpToLatest.Margin = new Thickness(0, 0, gutter, 12 + _effectiveBottomInset);
        if (_turnNavigator is not { } navigator) return;
        Grid.SetRowSpan(navigator, Grid.GetRowSpan(ChatItems));
        navigator.Margin = new Thickness(0, _effectiveTopInset, 0, _effectiveBottomInset);
    }

    /// Drags the transcript as the native thumb does: the position holds while rows measure.
    internal void DragFromNavigator(double offset) {
        if (_scroll is not { } scroll) return;
        if (!_thumbDragging) {
            _thumbDragging = true;
            CancelSmoothScroll();
            DropToggleAnchor();
            (DataContext as ChatTabViewModel)?.Topics.ReleaseCurrent();
        }
        if (ObservesReading) ReadingNavigation();
        var range = scroll.Extent.Height - scroll.Viewport.Height;
        if (range <= 0) return;
        _thumbFraction = Math.Clamp(offset / range, 0, 1);
        var target = _thumbFraction.Value * range;
        if (Math.Abs(scroll.Offset.Y - target) <= 0.5) {
            // Held against the top, the drag asks for earlier history, as Page Up there does.
            if (target <= 0.5) (DataContext as ChatTabViewModel)?.RequestOlder();
            return;
        }
        // The reader's own move, so reaching the top asks for earlier history as the native thumb does.
        var wasGesture = _readerGesture;
        _readerGesture = true;
        scroll.Offset = scroll.Offset.WithY(target);
        if (!wasGesture) Dispatcher.UIThread.Post(() => _readerGesture = false, DispatcherPriority.Background);
    }

    internal void EndNavigatorDrag() {
        if (!_thumbDragging) return;
        _thumbDragging = false;
        Dispatcher.UIThread.Post(() => {
            if (!_thumbDragging) _thumbFraction = null;
        }, DispatcherPriority.Background);
    }

    // The outline is a popover, so while it is open it draws over the Find bar it would otherwise sit under.
    internal void LiftNavigator(bool lifted) {
        if (_turnNavigator is { } navigator) navigator.ZIndex = lifted ? FindBar.ZIndex + 1 : NavigatorZIndex;
    }

    internal void ScrollFromNavigator(PointerWheelEventArgs e) {
        OnReaderGesture(this, e);
        OnChatWheelChanged(this, e);
    }

    internal void ScrollFromNavigator(ScrollGestureEventArgs e) {
        if (_scroll is not { } scroll || e.Delta.Y == 0) return;
        OnReaderGesture(this, e);
        var next = Math.Clamp(scroll.Offset.Y + e.Delta.Y, 0, scroll.ScrollBarMaximum.Y);
        if (next == scroll.Offset.Y) return;
        scroll.Offset = scroll.Offset.WithY(next);
        e.Handled = true;
    }

    internal void FocusAfterNavigator() {
        if (HasTranscriptSelection && ChatItems.Focus(InputModality.Method())) return;
        var index = NavigatorPanel?.GetReadingAnchor() is { } anchor ? ChatItems.Items.IndexOf(anchor.Row) : 0;
        FocusReadingAction(index);
    }

    internal void JumpFromNavigator(ChatTabViewModel chat, ChatItemViewModel row, bool focusRow) {
        if (!ReferenceEquals(chat, DataContext) || !chat.CanNavigateTranscript) return;
        var target = row.SelectionKey is { } key
            ? chat.Topics.Everything().FirstOrDefault(item => item.SelectionKey == key) : row;
        if (target is null || !chat.Topics.MakeVisible(target)) return;
        ReadingNavigation();
        // A jump to the last loaded prompt can clamp to the end. Keep reading there through appends.
        _holdRestoredPosition = true;
        ShowRow(target, preserveSelection: true);
        // A click on the map leaves focus where it was, as a click on the scrollbar does.
        var index = focusRow ? ChatItems.Items.IndexOf(target) : -1;
        if (index >= 0) {
            ChatItems.UpdateLayout();
            FocusReadingAction(index);
        }
    }
}
