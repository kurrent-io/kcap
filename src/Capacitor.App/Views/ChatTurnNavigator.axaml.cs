using System.Collections.Specialized;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Views;

/// A gutter beside the transcript: a map of where turns start, which jumps to the turn under a click, and an
/// outline of the loaded turns for the keyboard and assistive technology.
internal sealed partial class ChatTurnNavigator : UserControl {
    internal const double GutterWidth = 28;
    internal const double GutterInset = 8;
    internal const double ReservedWidth = GutterWidth + GutterInset;
    const double PeekGap = 6;
    const double DragThreshold = 3;
    const double OutlineMaxHeight = 420;
    readonly ChatTurnIndex _index = new();
    readonly List<ChatTurnOutlineEntry> _outline = [];
    readonly AvaloniaList<ChatTurnOutlineEntry> _shown = [];
    readonly DispatcherTimer _settle = new() { Interval = TimeSpan.FromMilliseconds(400) };
    ChatTabView? _view;
    ChatTabViewModel? _chat;
    ScrollViewer? _scroll;
    TopLevel? _outlineRoot;
    DispatcherOperation? _refresh;
    DispatcherOperation? _checkFocus;
    ChatItemViewModel? _readingRow;
    IInputElement? _returnFocus;
    Point? _hover;
    Point? _press;
    double _grab;
    bool _dragging;
    /// Whether the press landed on the pill where it was then; scrolling can move the pill under a held press.
    bool _pressedOnPill;
    bool _rebuild;
    bool _hasEarlier;
    bool _showNumberColumn;
    bool _omitsPartial;
    bool _readingPartial;
    int _outlineStarts;

    public ChatTurnNavigator() {
        InitializeComponent();
        IsVisible = false;
        TurnMap.Index = _index;
        _settle.Tick += (_, _) => {
            _settle.Stop();
            ReleaseMap();
        };
        LatestButton.Click += (_, _) => _view?.JumpToLatestFromNavigator();
        OutlineToggle.ChangeOutline = open => {
            if (open) OpenOutline();
            else CloseOutline(restoreFocus: true);
        };
        // The ring goes on the capsule, which owns the shape, and only for keyboard focus.
        OutlineToggle.GotFocus += (_, e) =>
            GutterChrome.Classes.Set("keyboardFocus", e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional);
        OutlineToggle.LostFocus += (_, _) => GutterChrome.Classes.Set("keyboardFocus", false);
        TurnMap.PointerEntered += (_, e) => Hover(e.GetPosition(TurnMap));
        TurnMap.PointerMoved += OnMapMoved;
        TurnMap.PointerExited += (_, _) => {
            if (_press is null) EndHover();
        };
        TurnMap.PointerPressed += OnMapPressed;
        TurnMap.PointerReleased += OnMapReleased;
        TurnMap.PointerCaptureLost += (_, _) => EndPress();
        GutterChrome.PointerWheelChanged += (_, e) => _view?.ScrollFromNavigator(e);
        GutterChrome.AddHandler(ScrollGestureEvent, (_, e) => _view?.ScrollFromNavigator(e));
        TurnList.ItemsSource = _shown;
        TurnList.AddHandler(TextInputEvent, OnOutlineTyping, RoutingStrategies.Tunnel);
        OutlineFilter.AddHandler(KeyDownEvent, OnFilterKey, RoutingStrategies.Tunnel);
        OutlineFilter.TextChanged += (_, _) => OnFilterChanged();
        ClearFilterButton.Click += (_, _) => ClearFilter();
        LoadEarlierButton.Click += (_, _) => RequestEarlierHistory();
        LoadEarlierButton.AddHandler(KeyDownEvent, OnLoadEarlierKey, RoutingStrategies.Tunnel);
        LoadEarlierButton.AddHandler(TextInputEvent, OnOutlineTyping, RoutingStrategies.Tunnel);
        TurnList.AddHandler(KeyDownEvent, OnOutlineKey, RoutingStrategies.Tunnel);
        TurnList.Activate = Activate;
        TurnList.AddHandler(TappedEvent, OnOutlineTap, RoutingStrategies.Bubble, handledEventsToo: true);
        KeyboardNavigation.SetTabNavigation(TurnList, KeyboardNavigationMode.Once);
        AddHandler(LostFocusEvent, OnLostFocus, RoutingStrategies.Bubble);
    }

    internal ChatTabViewModel? Chat => _chat;
    internal ItemsControl? Transcript => _view?.NavigatorTranscript;
    internal bool HasFocus => IsKeyboardFocusWithin;
    internal Button Latest => LatestButton;

    internal void Start(ChatTabView view, ChatTabViewModel chat, ScrollViewer scroll) {
        _view = view;
        _chat = chat;
        _scroll = scroll;
        TurnMap.Scroll = scroll;
        chat.Items.CollectionChanged += OnItemsChanged;
        chat.NavigatorHistoryChanged += OnHistoryChanged;
        scroll.ScrollChanged += OnScrollChanged;
        QueueRefresh();
    }

    internal void Stop() {
        _settle.Stop();
        _checkFocus?.Abort();
        _checkFocus = null;
        _refresh?.Abort();
        _refresh = null;
        if (_chat is { } chat) {
            chat.Items.CollectionChanged -= OnItemsChanged;
            chat.NavigatorHistoryChanged -= OnHistoryChanged;
        }
        if (_scroll is { } scroll) scroll.ScrollChanged -= OnScrollChanged;
        CloseOutline(restoreFocus: false);
        EndPress();
        EndHover();
        _index.Reset();
        _chat = null;
        _scroll = null;
        _view = null;
        TurnMap.Frozen = false;
        TurnMap.Panel = null;
        TurnMap.Scroll = null;
    }

    void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) {
        if (e.Action != NotifyCollectionChangedAction.Add || e.NewStartingIndex < _index.IndexedRows || _index.EndsInFold) _rebuild = true;
        if (e.Action == NotifyCollectionChangedAction.Reset) Withdraw();
        if (!_rebuild && _refresh is null && IsVisible && !TurnOutline.IsVisible
            && _chat is { CanNavigateTranscript: true } chat && chat.HasEarlierTurns == _hasEarlier) {
            _index.Append(chat.Items, _hasEarlier);
            TurnMap.InvalidateVisual();
            return;
        }
        QueueRefresh();
    }

    void OnHistoryChanged() {
        if (_chat?.CanNavigateTranscript != true) Withdraw();
        QueueRefresh();
    }

    void Withdraw() {
        if (HasFocus) _view?.FocusAfterNavigator();
        CloseOutline(restoreFocus: false);
        EndHover();
        _index.Reset();
        TurnMap.Frozen = false;
        SetAvailable(false);
    }

    void SetAvailable(bool available) {
        if (IsVisible == available) return;
        IsVisible = available;
        _view?.ShowNavigator(available);
    }

    void QueueRefresh() => _refresh ??= Dispatcher.UIThread.InvokeAsync(Refresh, DispatcherPriority.Background);

    void Refresh() {
        _refresh = null;
        if (_chat is not { CanNavigateTranscript: true } chat || _view is null) {
            Withdraw();
            return;
        }
        var earlier = chat.HasEarlierTurns;
        var rebuild = _rebuild || earlier != _hasEarlier;
        _hasEarlier = earlier;
        _rebuild = false;
        if (rebuild) _index.Reset();
        _index.Append(chat.Items, earlier);
        TurnMap.Panel = _view.NavigatorPanel;
        var available = _index.Starts.Count > 0 || earlier || (chat.Items.Count > 0 && TurnMap.Scrolls);
        if (!available) Withdraw();
        SetAvailable(available);
        if (TurnOutline.IsVisible) UpdateOutline(rebuild);
        // A drag scrolls on live geometry and shows no preview, as it does when the transcript scrolls.
        if (_hover is { } point && !_dragging) Hover(point);
        else TurnMap.InvalidateVisual();
    }

    void OnScrollChanged(object? sender, ScrollChangedEventArgs e) {
        if (!IsVisible && _chat is { CanNavigateTranscript: true, Items.Count: > 0 } && TurnMap.Scrolls) {
            QueueRefresh();
            return;
        }
        // Rows measured while the transcript scrolls would rescale the map under the reader, so it holds its
        // geometry until scrolling settles.
        if (IsVisible && !_dragging) {
            TurnMap.Frozen = true;
            _settle.Stop();
            _settle.Start();
        }
        if (_hover is { } point && !_dragging) Hover(point);
        else TurnMap.InvalidateVisual();
    }

    void Hover(Point point) {
        _hover = point;
        TurnMap.Frozen = true;
        TurnMap.IsWide = true;
        var onPill = OnPill(point);
        TurnMap.Hovered = TurnOutline.IsVisible || onPill ? -1 : TurnMap.DestinationAt(point);
        TurnMap.InvalidateVisual();
        if (TurnMap.Hovered < 0 && !onPill && !TurnOutline.IsVisible && TurnMap.OverUnloaded(point))
            ShowPeek("Earlier turns", null, _chat?.IsLoadingEarlierTurns == true ? "Loading…" : "Not loaded yet. Click to load them.", point);
        else ShowPeek(TurnMap.Hovered, point);
        ToolTip.SetTip(TurnMap, onPill && !TurnOutline.IsVisible ? PillTip : null);
    }

    static readonly string PillTip = $"Turn outline ({ShortcutLabels.TurnOutline})";

    // Where the turns are marked, a click on the viewport pill lists them instead of jumping into the view.
    bool OnPill(Point point) => TurnMap.OnPill(point);

    void EndHover() {
        _hover = null;
        ReleaseMap();
        TurnMap.IsWide = false;
        TurnMap.Hovered = -1;
        TurnMap.InvalidateVisual();
        TurnPeek.IsVisible = false;
        ToolTip.SetTip(TurnMap, null);
    }

    void ShowPeek(int at, Point point) {
        if (at < 0 || at >= _index.Starts.Count) {
            TurnPeek.IsVisible = false;
            return;
        }
        var destination = _index.Starts[at];
        // In a long session one mark covers several turns; the outline lists the ones the map cannot.
        var more = TurnMap.StartsInMark(at) - 1;
        var title = more > 0 ? string.Create(CultureInfo.CurrentCulture, $"{destination.Title} · {more:N0} more here") : destination.Title;
        ShowPeek(title, destination.Time, destination.Detail, point);
    }

    void ShowPeek(string title, string? time, string detail, Point point) {
        if (TurnMap.TranslatePoint(point, this) is not { } anchor) {
            TurnPeek.IsVisible = false;
            return;
        }
        PeekTitle.Text = title;
        PeekTime.Text = time;
        PeekTime.IsVisible = time is not null;
        PeekDetail.Text = detail;
        PeekDetail.IsVisible = detail.Length > 0;
        TurnPeek.IsVisible = true;
        TurnPeek.Measure(Size.Infinity);
        // The desired size includes the margin, which still holds the previous placement.
        var height = TurnPeek.DesiredSize.Height - TurnPeek.Margin.Top - TurnPeek.Margin.Bottom;
        var top = Math.Clamp(anchor.Y - height / 2, GutterInset, Math.Max(GutterInset, Bounds.Height - height - GutterInset));
        TurnPeek.Margin = new Thickness(0, top, ReservedWidth + PeekGap, 0);
    }

    void OnMapPressed(object? sender, PointerPressedEventArgs e) {
        if (!e.GetCurrentPoint(TurnMap).Properties.IsLeftButtonPressed || TurnMap.Viewport() is not { } viewport) return;
        var point = e.GetPosition(TurnMap);
        _press = point;
        _pressedOnPill = OnPill(point);
        _dragging = false;
        TurnMap.Frozen = true;
        // Taking hold of the outline keeps it under the pointer where it was grabbed; elsewhere it centres there.
        _grab = point.Y >= viewport.Top && point.Y <= viewport.Top + viewport.Height ? point.Y - viewport.Top : viewport.Height / 2;
        e.Pointer.Capture(TurnMap);
        e.Handled = true;
    }

    void OnMapMoved(object? sender, PointerEventArgs e) {
        var point = e.GetPosition(TurnMap);
        if (_press is not { } press) {
            Hover(point);
            return;
        }
        if (!_dragging) {
            if (Math.Abs(point.Y - press.Y) < DragThreshold) return;
            _dragging = true;
            // A drag scrolls as a thumb does, in proportion to the live extent the transcript holds it to.
            TurnMap.Frozen = false;
            TurnPeek.IsVisible = false;
            ToolTip.SetTip(TurnMap, null);
            TurnMap.Hovered = -1;
            CloseOutline(restoreFocus: TurnOutline.IsKeyboardFocusWithin);
        }
        _view?.DragFromNavigator(TurnMap.OffsetAt(point.Y - _grab));
        TurnMap.InvalidateVisual();
    }

    void OnMapReleased(object? sender, PointerReleasedEventArgs e) {
        if (_press is null || e.InitialPressMouseButton != MouseButton.Left) return;
        var dragged = _dragging;
        e.Pointer.Capture(null);
        EndPress();
        e.Handled = true;
        var point = e.GetPosition(TurnMap);
        var inside = new Rect(TurnMap.Bounds.Size).Contains(point);
        if (dragged) {
            if (inside) Hover(point);
            else EndHover();
            return;
        }
        // Releasing off the map cancels, and a release elsewhere on it goes where the preview now points.
        if (!inside) {
            EndHover();
            return;
        }
        if (_pressedOnPill && OnPill(point)) {
            if (TurnOutline.IsVisible) CloseOutline(restoreFocus: true);
            else OpenOutline(TurnMap.TranslatePoint(point, this)?.Y);
            return;
        }
        var at = TurnMap.DestinationAt(point);
        if (at < 0) {
            if (TurnMap.Scrolls) {
                CloseOutline(restoreFocus: TurnOutline.IsKeyboardFocusWithin);
                _view?.DragFromNavigator(TurnMap.OffsetAt(point.Y - _grab));
                _view?.EndNavigatorDrag();
                TurnMap.InvalidateVisual();
            }
            return;
        }
        if (_chat is not { CanNavigateTranscript: true } chat) return;
        var row = _index.Starts[at].Row;
        CloseOutline(restoreFocus: TurnOutline.IsKeyboardFocusWithin);
        _view?.JumpFromNavigator(chat, row, focusRow: false);
    }

    void EndPress() {
        _press = null;
        ReleaseMap();
        if (!_dragging) return;
        _dragging = false;
        _view?.EndNavigatorDrag();
    }

    // The map returns to live geometry once nothing holds it: no pointer on it, no outline, no scroll settling.
    void ReleaseMap() {
        if (_hover is null && _press is null && !TurnOutline.IsVisible && !_settle.IsEnabled) TurnMap.Frozen = false;
    }

    /// Opens the outline on the turn being read, beside the point of the map it was opened from (the viewport pill
    /// unless a click says otherwise), or moves focus back into it when it is already open.
    internal void OpenOutline(double? anchor = null) {
        if (!IsEffectivelyVisible || _chat?.CanNavigateTranscript != true) return;
        if (TurnOutline.IsVisible) {
            Select(TurnList.SelectedIndex);
            return;
        }
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        _returnFocus = focused is Visual visual && this.IsVisualAncestorOf(visual) ? OutlineToggle : focused;
        TurnPeek.IsVisible = false;
        ToolTip.SetTip(TurnMap, null);
        TurnMap.Frozen = true;
        TurnMap.Hovered = -1;
        TurnMap.InvalidateVisual();
        var reading = ReadingDestination();
        _readingRow = reading?.Row;
        _readingPartial = reading?.Partial == true;
        TurnOutline.IsVisible = true;
        _view?.LiftNavigator(true);
        OutlineToggle.SetOutlineOpen(true);
        _outlineRoot = TopLevel.GetTopLevel(this);
        _outlineRoot?.AddHandler(PointerPressedEvent, OnOutsidePress, RoutingStrategies.Tunnel);
        if (_outlineRoot is Window window) window.Deactivated += OnOutlineDeactivated;
        OutlineToggle.IsTabStop = false;
        UpdateOutline(rebuild: true);
        PlaceOutline(anchor ?? PillCentre());
        if (_shown.Count > 0) {
            TurnList.Focus(InputModality.Method());
            Select(ReadingIndex());
        } else if (LoadEarlierBar.IsVisible && LoadEarlierButton.IsEnabled) {
            LoadEarlierButton.Focus(InputModality.Method());
        } else {
            OutlineFilter.Focus(InputModality.Method());
        }
    }

    int ReadingIndex() {
        for (var i = 0; i < _shown.Count; i++)
            if (_shown[i].IsCurrent) return i;
        return _readingPartial ? 0 : _shown.Count - 1;
    }

    double PillCentre() => TurnMap.Viewport() is { } pill && TurnMap.TranslatePoint(new Point(0, pill.Top + pill.Height / 2), this) is { } centre
        ? centre.Y : GutterInset;

    void PlaceOutline(double anchor) {
        var room = Math.Max(0, Bounds.Height - 2 * GutterInset);
        TurnOutline.MaxHeight = Math.Min(OutlineMaxHeight, room);
        TurnOutline.Measure(Size.Infinity);
        // The desired size includes the margin, which still holds the previous placement.
        var height = TurnOutline.DesiredSize.Height - TurnOutline.Margin.Top - TurnOutline.Margin.Bottom;
        var top = Math.Clamp(anchor - height / 2, GutterInset, Math.Max(GutterInset, Bounds.Height - height - GutterInset));
        TurnOutline.Margin = new Thickness(GutterInset, top, ReservedWidth + PeekGap, 0);
    }

    ChatTurnDestination? ReadingDestination() {
        var at = _view is null ? -1 : TurnMap.DestinationInView(_view.NavigatorReadingLine);
        return at >= 0 ? _index.Starts[at] : null;
    }

    void UpdateOutline(bool rebuild) {
        var selected = TurnList.SelectedItem as ChatTurnOutlineEntry;
        var refocusList = TurnList.IsKeyboardFocusWithin;
        var hadEarlierFocus = LoadEarlierButton.IsKeyboardFocusWithin;
        var showNumberColumn = !_hasEarlier
            && _index.Starts.Any(start => start is { Row: UserTurnItem { IsUndelivered: false }, Number: > 0, Numbered: true });
        var omitsPartial = _index.Starts.Any(start => !start.Partial);
        if (showNumberColumn != _showNumberColumn || omitsPartial != _omitsPartial) {
            _showNumberColumn = showNumberColumn;
            _omitsPartial = omitsPartial;
            rebuild = true;
        }
        if (rebuild) {
            _outline.Clear();
            _outlineStarts = 0;
        }
        var added = _index.Starts.Skip(_outlineStarts)
            .Where(destination => !omitsPartial || !destination.Partial)
            .Select(destination => new ChatTurnOutlineEntry(destination, ReferenceEquals(destination.Row, _readingRow),
                ShowNumberColumn: showNumberColumn))
            .ToList();
        _outline.AddRange(added);
        _outlineStarts = _index.Starts.Count;
        UpdateEarlierBar();
        if (hadEarlierFocus && (!LoadEarlierBar.IsVisible || !LoadEarlierButton.IsEnabled)) refocusList = true;
        if (!rebuild && Filter.Length == 0) {
            AddShown(added);
            UpdateHeaderAndEmptyState();
            if (refocusList && !TurnList.IsKeyboardFocusWithin) {
                if (_shown.Count > 0) Select(Math.Max(0, TurnList.SelectedIndex), focus: true);
                else OutlineFilter.Focus(InputModality.Method());
            }
            return;
        }
        ShowOutline();
        UpdateHeaderAndEmptyState();
        // Refreshing the filtered rows drops the selection, which Enter in the filter still needs.
        if (selected is null && !refocusList) return;
        if (_shown.Count == 0) {
            if (refocusList) OutlineFilter.Focus(InputModality.Method());
            return;
        }
        var index = selected is not null ? IndexOfRow(selected.Destination.Row) : 0;
        Select(Math.Max(0, index), focus: refocusList);
    }

    void UpdateEarlierBar() {
        var loading = _chat?.IsLoadingEarlierTurns == true;
        LoadEarlierBar.IsVisible = _hasEarlier;
        LoadEarlierButton.IsEnabled = !loading;
        var label = loading ? "Loading earlier turns…" : "Load earlier history";
        if (LoadEarlierLabel.Text != label) LoadEarlierLabel.Text = label;
        AutomationProperties.SetName(LoadEarlierButton, label);
    }

    void UpdateHeaderAndEmptyState() {
        ClearFilterButton.IsVisible = (OutlineFilter.Text?.Length ?? 0) > 0;
        var status = Status(_index.Prompts, _shown.Count, _outline.Count, Filter.Length > 0, _hasEarlier, _chat?.IsLoadingEarlierTurns == true);
        if (HistoryStatus.Text != status) HistoryStatus.Text = status;
        if (_shown.Count > 0) {
            EmptyOutlineText.IsVisible = false;
        } else if (Filter.Length > 0) {
            EmptyOutlineText.Text = "No matching turns";
            EmptyOutlineText.IsVisible = true;
        } else if (!_hasEarlier) {
            EmptyOutlineText.Text = "No turns yet";
            EmptyOutlineText.IsVisible = true;
        } else {
            EmptyOutlineText.IsVisible = false;
        }
    }

    string Filter => OutlineFilter.Text?.Trim() ?? "";

    // The entries the filter keeps, each day named on its first entry.
    void ShowOutline() {
        var filter = Filter;
        _shown.Clear();
        AddShown(filter.Length == 0 ? _outline
            : _outline.Where(entry => entry.Summary.Contains(filter, StringComparison.CurrentCultureIgnoreCase)
                || entry.Number == filter));
    }

    void AddShown(IEnumerable<ChatTurnOutlineEntry> entries) {
        var day = _shown.LastOrDefault(entry => entry.Destination.Timestamp is not null)?.Destination.Timestamp?.Day;
        var shown = new List<ChatTurnOutlineEntry>();
        foreach (var entry in entries) {
            var next = entry.Destination.Timestamp?.Day;
            shown.Add(entry with { StartsDay = next is not null && next != day });
            day = next ?? day;
        }
        _shown.AddRange(shown);
    }

    int IndexOfRow(ChatItemViewModel row) {
        for (var i = 0; i < _shown.Count; i++) {
            if (ReferenceEquals(_shown[i].Destination.Row, row)
                || row.SelectionKey is { } key && _shown[i].Destination.Row.SelectionKey == key) return i;
        }
        return -1;
    }

    void OnFilterChanged() {
        if (!TurnOutline.IsVisible) return;
        ShowOutline();
        UpdateHeaderAndEmptyState();
        Select(Filter.Length == 0 ? ReadingIndex() : 0, focus: TurnList.IsKeyboardFocusWithin);
    }

    void ClearFilter() {
        OutlineFilter.Text = "";
        OutlineFilter.Focus(InputModality.Method());
    }

    // Typing in the list filters it, as it would in a command palette.
    void OnOutlineTyping(object? sender, TextInputEventArgs e) {
        if (string.IsNullOrWhiteSpace(e.Text) && Filter.Length == 0) return;
        OutlineFilter.Focus(InputModality.Method());
        OutlineFilter.Text += e.Text;
        OutlineFilter.CaretIndex = OutlineFilter.Text?.Length ?? 0;
        e.Handled = true;
    }

    void OnFilterKey(object? sender, KeyEventArgs e) {
        if (e.KeyModifiers != KeyModifiers.None) return;
        var index = TurnList.SelectedIndex;
        switch (e.Key) {
            case Key.Up: Select(index - 1, focus: false); break;
            case Key.Down: Select(index + 1, focus: false); break;
            case Key.Escape:
                if (Filter.Length > 0) OutlineFilter.Text = "";
                else CloseOutline(restoreFocus: true);
                break;
            case Key.Enter:
                if (TurnList.SelectedItem is ChatTurnOutlineEntry entry) Activate(entry);
                break;
            default: return;
        }
        e.Handled = true;
    }

    static string Status(int prompts, int shown, int total, bool filtered, bool earlier, bool loading) {
        if (filtered) {
            return shown == 0 ? "0 matches" : string.Create(CultureInfo.CurrentCulture, $"{shown:N0} of {total:N0}");
        }
        var turns = prompts switch {
            0 => "",
            1 => "1 turn",
            _ => string.Create(CultureInfo.CurrentCulture, $"{prompts:N0} turns"),
        };
        if (earlier) {
            if (turns.Length > 0) return $"Latest {turns}";
            return loading ? "Loading…" : "Earlier turns";
        }
        return turns.Length == 0 ? "No prompts yet" : turns;
    }

    void Select(int index, bool focus = true) {
        if (_shown.Count == 0) return;
        index = Math.Clamp(index, 0, _shown.Count - 1);
        TurnList.SelectedIndex = index;
        TurnList.ScrollIntoView(index);
        if (!focus) return;
        TurnList.UpdateLayout();
        if (TurnList.ContainerFromIndex(index) is not Control item || !item.Focus(InputModality.Method(NavigationMethod.Directional)))
            TurnList.Focus(InputModality.Method());
    }

    void OnOutlineKey(object? sender, KeyEventArgs e) {
        if (e.KeyModifiers != KeyModifiers.None) return;
        var index = TurnList.SelectedIndex;
        // ReSharper disable once SwitchStatementHandlesSomeKnownEnumValuesWithDefault
        switch (e.Key) {
            case Key.Up:
                if (index <= 0 && LoadEarlierBar.IsVisible && LoadEarlierButton.IsEnabled)
                    LoadEarlierButton.Focus(InputModality.Method(NavigationMethod.Directional));
                else Select(index - 1);
                break;
            case Key.Down: Select(index + 1); break;
            case Key.Home: Select(0); break;
            case Key.End: Select(_shown.Count - 1); break;
            case Key.Escape:
                if (Filter.Length > 0) OutlineFilter.Text = "";
                else CloseOutline(restoreFocus: true);
                break;
            case Key.Enter:
            case Key.Space:
                if (TurnList.SelectedItem is ChatTurnOutlineEntry entry) Activate(entry);
                break;
            default: return;
        }
        e.Handled = true;
    }

    void OnLoadEarlierKey(object? sender, KeyEventArgs e) {
        if (e.KeyModifiers != KeyModifiers.None) return;
        switch (e.Key) {
            case Key.Down:
            case Key.Home:
                if (_shown.Count > 0) Select(0);
                break;
            case Key.End:
                if (_shown.Count > 0) Select(_shown.Count - 1);
                break;
            case Key.Escape:
                if (Filter.Length > 0) OutlineFilter.Text = "";
                else CloseOutline(restoreFocus: true);
                break;
            default: return;
        }
        e.Handled = true;
    }

    void OnOutlineTap(object? sender, TappedEventArgs e) {
        if (e.Source is not Visual source
            || source.GetSelfAndVisualAncestors().OfType<ListBoxItem>().FirstOrDefault() is not { DataContext: ChatTurnOutlineEntry entry }) return;
        Activate(entry);
        e.Handled = true;
    }

    void RequestEarlierHistory() {
        if (!TurnOutline.IsVisible || _chat is not { CanNavigateTranscript: true } chat) return;
        if (!chat.HasEarlierTurns || !chat.RequestOlder()) return;
        if (LoadEarlierButton.IsKeyboardFocusWithin) {
            if (_shown.Count > 0) Select(Math.Max(0, TurnList.SelectedIndex), focus: true);
            else OutlineFilter.Focus(InputModality.Method());
        }
        UpdateOutline(rebuild: false);
        LiveAnnouncer.Polite(this, "Loading earlier history");
    }

    void Activate(ChatTurnOutlineEntry entry) {
        if (!TurnOutline.IsVisible || _chat is not { CanNavigateTranscript: true } chat) return;
        CloseOutline(restoreFocus: true);
        _view?.JumpFromNavigator(chat, entry.Destination.Row, focusRow: true);
    }

    void OnLostFocus(object? sender, FocusChangedEventArgs e) {
        if (!TurnOutline.IsVisible) return;
        _checkFocus ??= Dispatcher.UIThread.InvokeAsync(() => {
            _checkFocus = null;
            if (!IsKeyboardFocusWithin) CloseOutline(restoreFocus: false);
        }, DispatcherPriority.Input);
    }

    void OnOutsidePress(object? sender, PointerPressedEventArgs e) {
        if (e.Source is not Visual source || !this.IsVisualAncestorOf(source)) CloseOutline(restoreFocus: false);
    }

    void OnOutlineDeactivated(object? sender, EventArgs e) => CloseOutline(restoreFocus: false);

    void CloseOutline(bool restoreFocus) {
        if (!TurnOutline.IsVisible) return;
        if (_outlineRoot is Window window) window.Deactivated -= OnOutlineDeactivated;
        _outlineRoot?.RemoveHandler(PointerPressedEvent, OnOutsidePress);
        _outlineRoot = null;
        OutlineToggle.IsTabStop = true;
        OutlineToggle.SetOutlineOpen(false);
        var returnFocus = _returnFocus;
        _returnFocus = null;
        TurnOutline.IsVisible = false;
        if (restoreFocus && !(returnFocus is Visual { IsEffectivelyVisible: true } visual && visual.IsAttachedToVisualTree()
                && returnFocus.Focus(InputModality.Method())))
            OutlineToggle.Focus(InputModality.Method());
        _view?.LiftNavigator(false);
        ReleaseMap();
        OutlineFilter.Text = "";
        ClearFilterButton.IsVisible = false;
        LoadEarlierBar.IsVisible = false;
        EmptyOutlineText.IsVisible = false;
        _outline.Clear();
        _shown.Clear();
        _outlineStarts = 0;
        _showNumberColumn = false;
        _omitsPartial = false;
        _readingPartial = false;
        _readingRow = null;
    }
}
