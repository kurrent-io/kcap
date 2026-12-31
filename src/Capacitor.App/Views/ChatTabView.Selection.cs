using System.Collections.Specialized;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Views;

public partial class ChatTabView {
    ChatTabViewModel? _selectionChat;
    ChatSelection? _range;
    IDisposable? _selectionLabels;
    (IPointer Pointer, Point Position, ChatSelection.Point Anchor)? _rangePress;
    IPointer? _rangePointer;
    long _rangeLimit;

    void ObserveTranscriptSelection() {
        var chat = this.IsAttachedToVisualTree() ? DataContext as ChatTabViewModel : null;
        if (ReferenceEquals(chat, _selectionChat)) return;
        DetachTranscriptSelection();
        if (chat is null) return;

        _selectionChat = chat;
        _range = chat.Selection;
        _range.Labels = GetValue(MarkdownView.AgentLinksProperty);
        _range.Changed += OnRangeChanged;
        _range.EndpointTextChanged += OnSelectionEndpointTextChanged;
        _selectionLabels = _range.Labels?.Titled.Subscribe(_ => _range?.InvalidateEndpointText());
        chat.Items.CollectionChanged += OnSelectionItemsChanged;
        ChatItems.AddHandler(PointerPressedEvent, OnTranscriptPress, RoutingStrategies.Tunnel);
        ChatItems.AddHandler(PointerMovedEvent, OnTranscriptMove, RoutingStrategies.Tunnel, handledEventsToo: true);
        ChatItems.AddHandler(PointerReleasedEvent, OnTranscriptRelease, RoutingStrategies.Tunnel, handledEventsToo: true);
        ChatItems.AddHandler(KeyDownEvent, OnTranscriptKey, RoutingStrategies.Tunnel);
        BindJumpKeys(JumpToLatest, bind: true);
        if (_turnNavigator is { } navigator) BindJumpKeys(navigator.Latest, bind: true);
        ChatItems.AddHandler(PointerCaptureLostEvent, OnTranscriptCaptureLost);
        LayoutUpdated += OnSelectionLayout;
        ChatItems.Focusable = true;
        AutomationProperties.SetHelpText(ChatItems, "Hold Shift and use the arrow keys to extend the transcript selection.");
        SelectionOverlay.Paint = PaintTranscriptSelection;
        SelectionOverlay.IsVisible = true;
        RefreshJumpToLatest();
    }

    void DetachTranscriptSelection() {
        if (_selectionChat is not { } chat || _range is not { } range) return;
        EndTranscriptDrag();
        range.Changed -= OnRangeChanged;
        range.EndpointTextChanged -= OnSelectionEndpointTextChanged;
        range.Clear();
        _selectionLabels?.Dispose();
        _selectionLabels = null;
        range.Labels = null;
        chat.Items.CollectionChanged -= OnSelectionItemsChanged;
        _selectionChat = null;
        _range = null;
        LayoutUpdated -= OnSelectionLayout;
        ChatItems.RemoveHandler(PointerPressedEvent, OnTranscriptPress);
        ChatItems.RemoveHandler(PointerMovedEvent, OnTranscriptMove);
        ChatItems.RemoveHandler(PointerReleasedEvent, OnTranscriptRelease);
        ChatItems.RemoveHandler(KeyDownEvent, OnTranscriptKey);
        BindJumpKeys(JumpToLatest, bind: false);
        if (_turnNavigator is { } navigator) BindJumpKeys(navigator.Latest, bind: false);
        ChatItems.RemoveHandler(PointerCaptureLostEvent, OnTranscriptCaptureLost);
        ChatItems.Focusable = false;
        AutomationProperties.SetHelpText(ChatItems, null);
        SelectionOverlay.Paint = null;
        SelectionOverlay.IsVisible = false;
        if (JumpToLatest.IsFocused || NavigatorLatest?.IsFocused == true || ChatItems.IsFocused) ComposerInput.Focus();
        JumpToLatest.IsVisible = false;
        _turnNavigator?.Latest.SetCurrentValue(IsVisibleProperty, false);
    }

    void BindJumpKeys(Button jump, bool bind) {
        jump.RemoveHandler(KeyDownEvent, OnTranscriptKey);
        if (bind) jump.AddHandler(KeyDownEvent, OnTranscriptKey, RoutingStrategies.Tunnel);
    }

    bool JumpHasFocus => JumpToLatest.IsFocused || NavigatorLatest?.IsFocused == true;

    void OnSelectionItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) {
        if (_range is { Focus: not null } range && e.Action is not NotifyCollectionChangedAction.Add)
            range.TryRange(out _, out _);
    }

    void OnSelectionLayout(object? sender, EventArgs e) {
        _range?.CheckFeed();
        if (_range?.HasRange == true) SelectionOverlay.InvalidateVisual();
        RefreshJumpToLatest();
    }

    void OnSelectionEndpointTextChanged() {
        if (HasTranscriptSelection) SelectionOverlay.InvalidateVisual();
    }

    void OnRangeChanged() {
        if (_range?.Focus is null) EndTranscriptDrag();
        else ChatItems.Focusable = true;
        if (HasTranscriptSelection) {
            ReadingNavigation();
            FollowTail = false;
            CancelSmoothScroll();
        }
        SelectionOverlay.InvalidateVisual();
        RefreshJumpToLatest();
    }

    internal bool HasTranscriptSelection => _range?.HasRange == true;

    internal bool HasTranscriptSelectionIn(ChatItemViewModel row) => _range?.IsWithin(row) == true;

    internal string? TranscriptSelectionIn(ChatItemViewModel row) =>
        _range?.IsWithin(row) == true ? _range.CopyText() : null;

    internal void ClearTranscriptSelection() {
        EndTranscriptDrag();
        _range?.Clear();
    }

    void RefreshJumpToLatest() {
        if (_range is null) return;
        // Changing the action row's height during capture would move the viewport edge under the pointer.
        if (_rangePointer is not null) return;
        var show = !FollowTail && ChatItems.ItemCount > 0;
        var navigatorLatest = NavigatorLatest;
        var floating = show && navigatorLatest is null;
        var restoreFocus = (!floating && JumpToLatest.IsFocused) || (!show && navigatorLatest?.IsFocused == true);
        if (restoreFocus) {
            ChatItems.Focusable = true;
            ChatItems.Focus(InputModality.Method());
        }
        JumpToLatest.IsVisible = floating;
        _turnNavigator?.Latest.SetCurrentValue(IsVisibleProperty, show && navigatorLatest is not null);
        if (restoreFocus) RestoreLatestActionAfterLayout();
    }

    void OnJumpToLatest(object? sender, RoutedEventArgs e) {
        if (_range is null) return;
        ChatItems.Focusable = true;
        ChatItems.Focus(InputModality.Method());
        ResumeFollowing();
        RestoreLatestActionAfterLayout();
    }

    void RestoreLatestActionAfterLayout() {
        var range = _range;
        Dispatcher.UIThread.Post(() => {
            if (ChatItems.IsFocused && ReferenceEquals(range, _range)) FocusReadingAction(ChatItems.ItemCount - 1);
        }, DispatcherPriority.Loaded);
    }

    void FocusReadingAction(int preferredIndex) {
        if (_scroll is not { } scroll) return;
        var (method, rowMethod) = (InputModality.Method(), InputModality.Method(NavigationMethod.Directional));
        var viewport = new Rect(scroll.Viewport);
        var visible = ChatItems.GetRealizedContainers()
            .Where(row => ChatSelectionOverlay.BoundsIn(row, scroll) is { } bounds && bounds.Intersects(viewport))
            .OrderBy(row => Math.Abs(ChatItems.IndexFromContainer(row) - preferredIndex));
        foreach (var row in visible) {
            if (ChatTranscriptKeyboard.FocusFirst(row, rowMethod) is null) continue;
            ChatItems.Focusable = false;
            return;
        }
        if (TryFocus(JumpToLatest) || (NavigatorLatest is { } latest && TryFocus(latest)) || TryFocus(ComposerInput)) {
            ChatItems.Focusable = false;
            return;
        }
        ChatItems.Focusable = true;
        ChatItems.Focus(method);

        bool TryFocus(Control control) =>
            control is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } && control.Focus(method);
    }

    void OnTranscriptPress(object? sender, PointerPressedEventArgs e) {
        if (_range is null || e.Pointer.Type == PointerType.Touch
            || e.GetCurrentPoint(ChatItems).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        if (e.Source is not Visual source || IsInteractive(source, allowSummary: true)) return;
        ClearTranscriptSelection();
        if (e.ClickCount != 1) return;
        EnsureChatScroll();
        if (_scroll is null) return;
        var point = e.GetPosition(_scroll);
        var container = source.GetSelfAndVisualAncestors().OfType<Control>().FirstOrDefault(c => ChatItems.IndexFromContainer(c) >= 0);
        if (container?.DataContext is not ChatItemViewModel { SelectionKey: not null } row) return;
        if (ChatSelectionOverlay.Hit(container, row, _range.Read(row), _scroll, point, ChatItems.IndexFromContainer(container), out _) is { } anchor)
            _rangePress = (e.Pointer, point, anchor);
        _rangeLimit = _range.LatestLine;
    }

    static bool IsInteractive(Visual source, bool allowSummary = false) => source.GetSelfAndVisualAncestors().Any(c =>
        c is TextBox or ScrollBar or Thumb or MarkdownImage or ToolImagePreview
        || c is TextBlock { Name: "ToolRowDetail", DataContext: ToolCallItem { CanOpenFile: true } }
        || c is Button button && (!allowSummary || !button.Classes.Contains("toolSummary")));

    void OnTranscriptMove(object? sender, PointerEventArgs e) {
        if (_range is not { } range || _scroll is null || !e.GetCurrentPoint(ChatItems).Properties.IsLeftButtonPressed) return;
        var point = e.GetPosition(_scroll);
        if (_rangePointer != e.Pointer) {
            if (_rangePress is not { } press || press.Pointer != e.Pointer || new Vector(point.X - press.Position.X, point.Y - press.Position.Y).SquaredLength < 16) return;
            if (!range.CanStart(press.Anchor)) {
                EndTranscriptDrag();
                return;
            }
            _rangePointer = e.Pointer;
            _rangePress = null;
            range.Set(press.Anchor, press.Anchor);
            foreach (var markdown in _selectedMarkdown.ToArray()) markdown.ClearSelection();
            if (e.Pointer.Captured is Visual source
                && source.FindAncestorOfType<SelectableTextBlock>(includeSelf: true) is { } plain)
                plain.ClearSelection();
            // The stable list owns capture and focus so the starting row can recycle.
            e.Pointer.Capture(ChatItems);
            ChatItems.Focus();
            _primaryPointer = e.Pointer;
            DropToggleAnchor();
            FollowTail = false;
            _dragView = null;
            _dragSelecting = true;
        }
        ExtendTranscriptDrag(point);
        _dragInScroll = point;
        QueueEdgeScroll();
        e.Handled = true;
    }

    void ExtendTranscriptDrag(Point point) {
        // Validating takes up output appended to a selected command since the press, and drops a stale endpoint.
        if (_range is not { } range || _scroll is null || !range.TryRange(out _, out _)) return;
        var viewport = new Rect(_scroll.Viewport);
        point = new Point(point.X, Math.Clamp(point.Y, 0, Math.Max(0, viewport.Bottom - 1)));
        ChatSelection.Point? nearest = null;
        var distance = double.PositiveInfinity;
        var candidates = new List<(Control Container, ChatItemViewModel Row, double Gap)>();
        foreach (var container in ChatItems.GetRealizedContainers()) {
            if (!container.IsEffectivelyVisible || container.DataContext is not ChatItemViewModel { SelectionKey.Line: var line } row
                || line > _rangeLimit || ChatSelectionOverlay.BoundsIn(container, _scroll) is not { } bounds
                || !bounds.Intersects(viewport)) continue;
            candidates.Add((container, row, VerticalGap(point.Y, bounds)));
        }
        candidates.Sort(static (a, b) => a.Gap.CompareTo(b.Gap));
        foreach (var (container, row, rowGap) in candidates) {
            if (rowGap >= distance) break;
            var text = range.TextOf(row);
            if (text.Length > 0 && ChatSelectionOverlay.Hit(container, row, text, _scroll, point,
                    ChatItems.IndexFromContainer(container), out var gap, viewport) is { } focus && gap < distance)
                (nearest, distance) = (focus, gap);
        }
        if (nearest is { } endpoint) range.Extend(endpoint);
    }

    static double VerticalGap(double y, Rect bounds) => Math.Abs(y - Math.Clamp(y, bounds.Top, bounds.Bottom));

    Control? NearestSelectionRow(Visual relativeTo, double y) {
        Control? best = null;
        var distance = double.PositiveInfinity;
        foreach (var container in ChatItems.GetRealizedContainers()) {
            if (!container.IsEffectivelyVisible || container.DataContext is not ChatItemViewModel { SelectionKey: not null } row
                || ChatSelectionOverlay.BoundsIn(container, relativeTo) is not { } bounds || bounds.Height <= 1) continue;
            var gap = VerticalGap(y, bounds);
            if (gap >= distance || _range?.Read(row) is not { Length: > 0 }) continue;
            (best, distance) = (container, gap);
        }
        return best;
    }

    void OnTranscriptRelease(object? sender, PointerReleasedEventArgs e) {
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        if (_rangePointer == e.Pointer) {
            if (_scroll is not null) ExtendTranscriptDrag(e.GetPosition(_scroll));
            EndTranscriptDrag();
            if (HasTranscriptSelection && JumpHasFocus) ChatItems.Focus(NavigationMethod.Pointer);
            e.Handled = true;
            return;
        }
        if (_rangePress is { } press && press.Pointer == e.Pointer && _range is { } range
            && e.Source is Visual source && !IsInteractive(source) && range.CanStart(press.Anchor)) {
            range.Set(press.Anchor, press.Anchor);
        }
        EndTranscriptDrag();
    }

    void OnTranscriptCaptureLost(object? sender, PointerCaptureLostEventArgs e) {
        if (ReferenceEquals(e.Source, ChatItems) && ReferenceEquals(e.Pointer, _rangePointer)) EndTranscriptDrag();
    }

    void EndTranscriptDrag() {
        _rangePress = null;
        if (_rangePointer is not { } pointer) return;
        _rangePointer = null;
        _dragSelecting = false;
        if (ReferenceEquals(pointer.Captured, ChatItems)) pointer.Capture(null);
        RefreshJumpToLatest();
    }

    void OnTranscriptKey(object? sender, KeyEventArgs e) {
        if (_range is not { } range || e.Source is not Visual source || OriginatesFromTextBox(e)) return;
        // The jump button can receive focus when a keyboard range makes it appear.
        var onJump = ReferenceEquals(sender, JumpToLatest) || ReferenceEquals(sender, NavigatorLatest);
        if (onJump ? !range.HasRange : IsInteractive(source) && e.KeyModifiers != KeyModifiers.Shift) return;
        var hotkeys = Application.Current?.PlatformSettings?.HotkeyConfiguration;
        if (hotkeys?.Copy.Any(g => g.Matches(e)) == true
            && TranscriptSelectionCopy(source as SelectableTextBlock) is not null) {
            e.Handled = true;
            return;
        }
        if (e is { Key: Key.Escape, KeyModifiers: KeyModifiers.None } && range.Focus is { } endpoint) {
            e.Handled = range.HasRange || _rangePointer is not null;
            var endIndex = range.IndexOf(endpoint);
            ClearTranscriptSelection();
            if (ChatItems.IsFocused || onJump) FocusReadingAction(endIndex);
            return;
        }
        if (e.KeyModifiers != KeyModifiers.Shift) {
            // Restore a row action so the bubbling Up/Down handler can navigate from it.
            if (ChatItems.IsFocused && e is { KeyModifiers: KeyModifiers.None, Key: Key.Up or Key.Down }) {
                var readingIndex = range.Focus is { } cursor ? range.IndexOf(cursor) : ChatItems.ItemCount - 1;
                ClearTranscriptSelection();
                FocusReadingAction(readingIndex);
            }
            return;
        }
        var direction = e.Key switch {
            Key.Left or Key.Up => -1,
            Key.Right or Key.Down => 1,
            _ => 0,
        };
        if (direction == 0) return;
        var message = e.Key is Key.Up or Key.Down;
        EnsureChatScroll();
        if (_scroll is null) return;
        if (range.Focus is null) {
            var container = source.GetSelfAndVisualAncestors().OfType<Control>().FirstOrDefault(c => ChatItems.IndexFromContainer(c) >= 0)
                ?? NearestSelectionRow(_scroll, Math.Max(0, _scroll.Viewport.Height - 1));
            if (container?.DataContext is not ChatItemViewModel { SelectionKey: not null } row
                || range.Read(row) is not { Length: > 0 } text) return;
            var at = ChatSelection.Point.At(row, text, direction < 0 ? text.Length : 0, ChatItems.IndexFromContainer(container));
            range.Set(at, at);
        }
        if (!range.Move(direction, message) || range.Focus is not { } focus) return;
        // The endpoint's row is laid out before a link chip in it can be stepped over whole.
        if (!message && range.IndexOf(focus) is >= 0 and var moving && ChatItems.ContainerFromIndex(moving) is null) {
            ChatItems.ScrollIntoView(moving);
            ChatItems.UpdateLayout();
        }
        if (!message && ChatItems.ContainerFromIndex(range.IndexOf(focus)) is { } moved
            && ChatSelectionOverlay.OutsideEmbedded(moved, focus.Text, focus.Offset, direction) is var whole && whole != focus.Offset) {
            range.Extend(focus with { Offset = whole });
            focus = range.Focus ?? focus;
        }
        e.Handled = true;
        ChatItems.Focus(InputModality.Method(NavigationMethod.Directional));
        FollowTail = false;
        var index = range.IndexOf(focus);
        if (index >= 0) RevealSelectionFocus(index, focus, _scroll);
        RefreshJumpToLatest();
    }

    // The endpoint stays in the reading area, clear of the glass header and composer the transcript runs under.
    void RevealSelectionFocus(int index, ChatSelection.Point focus, ScrollViewer scroll) {
        var top = _effectiveTopInset;
        var bottom = Math.Max(top, scroll.Viewport.Height - _effectiveBottomInset);
        if (ChatItems.ContainerFromIndex(index) is not { } shown
            || ChatSelectionOverlay.BoundsIn(shown, scroll) is not { } bounds
            || bounds.Bottom <= 0 || bounds.Top >= scroll.Viewport.Height) {
            // A row taller than the view can come in with the endpoint still outside it.
            ChatItems.ScrollIntoView(index);
            ChatItems.UpdateLayout();
        }
        if (ChatItems.ContainerFromIndex(index) is not { } row || ChatSelectionOverlay.Caret(row, focus, scroll) is not { } caret) return;
        var delta = caret.Top < top ? caret.Top - top : Math.Max(0, caret.Bottom - bottom);
        if (Math.Abs(delta) > 0.5) scroll.Offset = new Vector(scroll.Offset.X, scroll.Offset.Y + delta);
    }

    /// A copy waits behind any earlier clipboard write, so one taken from the transcript writes only if the
    /// conversation it came from is still the admitted one when its turn comes.
    internal Func<bool> TranscriptCopyGuard(Visual source) {
        if (_range is not { } range || !ChatItems.IsVisualAncestorOf(source)) return static () => true;
        var feed = range.CurrentFeed;
        return () => feed is not null && IsEffectivelyVisible && ReferenceEquals(range, _range) && ReferenceEquals(feed, range.CurrentFeed);
    }

    internal Task? TranscriptSelectionCopy(SelectableTextBlock? plain = null) {
        if (_range is not { } range || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard
            || plain is not null && !ChatItems.IsVisualAncestorOf(plain)) return null;

        // The text is what was selected when Copy was asked for; the write still needs the same admitted feed,
        // taken first so it is never newer than the text it lets through.
        var feed = range.CurrentFeed;
        string? text;
        if (range.HasRange) text = range.CopyText();
        else if (plain?.SelectedText is { Length: > 0 } selected) text = selected;
        else return null;
        return MarkdownClipboard.InOrder(async () => {
            if (text is null || feed is null || !IsEffectivelyVisible || !ReferenceEquals(range, _range)
                || !ReferenceEquals(feed, range.CurrentFeed)) return;
            try {
                await clipboard.SetTextAsync(text);
                LiveAnnouncer.Polite(ChatItems, "Copied");
            } catch (Exception ex) {
                Console.Error.WriteLine($"kcap: transcript copy failed: {ex.Message}");
                LiveAnnouncer.Polite(ChatItems, "Copy failed");
            }
        });
    }

    void PaintTranscriptSelection(DrawingContext context) {
        if (_range is not { HasRange: true } range || SelectionOverlay.Foreground is not { } brush || _scroll is null) return;
        if (!range.TryRange(out var start, out var end, forPaint: true)) {
            // Clearing the range invalidates the overlay, which is illegal during Render.
            Dispatcher.UIThread.Post(() => range.TryRange(out _, out _));
            return;
        }
        var viewport = new Rect(0, 0, _scroll.Viewport.Width, _scroll.Viewport.Height);
        using var clip = context.PushClip(viewport);
        foreach (var container in ChatItems.GetRealizedContainers()) {
            var index = ChatItems.IndexFromContainer(container);
            if (index < start.Index || index > end.Index || container.DataContext is not ChatItemViewModel row
                || ChatSelectionOverlay.BoundsIn(container, SelectionOverlay) is not { } bounds || !bounds.Intersects(viewport)) continue;
            var text = range.TextOf(row);
            var from = index == start.Index ? start.Point.Offset : 0;
            var to = index == end.Index ? end.Point.Offset : text.Length;
            foreach (var run in ChatSelectionOverlay.Runs(container, text)) {
                var begin = Math.Max(from, run.Start);
                var finish = Math.Min(to, run.Start + run.Length);
                if (begin >= finish || run.Block.TranslatePoint(new Point(run.Block.Padding.Left, run.Block.Padding.Top), SelectionOverlay) is not { } origin)
                    continue;
                var native = run.ToNative(begin);
                foreach (var rect in run.Block.TextLayout.HitTestTextRange(native, run.ToNative(finish) - native))
                    context.FillRectangle(brush, rect.Translate(origin));
            }
        }
    }
}
