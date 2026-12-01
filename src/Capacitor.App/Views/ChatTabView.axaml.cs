using System.Collections.Specialized;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.Composer;
using Capacitor.App.ViewModels.GroupChats;

namespace Capacitor.App.Views;

/// Follow-tail follows layout changes until the reader scrolls away, and resumes when they
/// return to the bottom. Gestures distinguish deliberate scrolling from layout adjustments.
public partial class ChatTabView : UserControl, IHeaderOverlapHost {
    const double BottomTolerance = 2;
    const double WheelStep = 50;
    const double SmoothHalfLifeSeconds = 0.032;

    readonly HashSet<MarkdownView> _selectedMarkdown = [];
    IDisposable? _sendSubscription;
    ChatFindViewModel? _find;
    ChatTopics? _topics;
    MarkdownView? _currentFindView;
    ScrollViewer? _scroll;
    ChatTailPanel? _tailPanel;
    ScrollBar? _verticalScrollBar;
    double _effectiveTopInset;
    double _effectiveBottomInset;
    readonly Composer _composer;
    bool FollowTail {
        get;
        set {
            if (field == value) return;
            field = value;
            // ScrollToEnd leaves an infinite requested offset, which follows a growing extent on its own.
            if (!value && _range is not null && _scroll is { } scroll)
                scroll.SetCurrentValue(ScrollViewer.OffsetProperty, scroll.Offset);
            RefreshJumpToLatest();
            if (_readingKey is not null) QueueReadingCapture();
        }
    } = true;
    /// Armed by a gesture inside the list and released once the dispatcher queue drains past
    /// layout, so it covers exactly the scroll changes that gesture produced — an expansion click
    /// or a wheel notch — and not the appends that land later.
    bool _readerGesture;
    bool _thumbDragging;
    bool _dragSelecting;
    bool _edgeScrollQueued;
    Point _dragInScroll;
    MarkdownView? _dragView;
    /// A press is in flight. Follow-tail must not move the transcript under that pointer, or a
    /// link click is measured as a drag and dropped.
    IPointer? _primaryPointer;
    TopLevel? _pointerRoot;
    bool _tailDeferred;
    bool PrimaryDown => _primaryPointer is not null;
    double? _thumbFraction;
    double _smoothRemaining;
    bool _smoothFrameQueued;
    TimeSpan _lastSmoothFrame;
    /// Keep the toggled header at its viewport Y while the group's height settles.
    object? _anchorItem;
    Button? _anchorSummary;
    double _anchorY;
    bool _restoringAnchor;
    int _anchorPasses;
    bool _anchorLaidOut;

    public ChatTabView() {
        InitializeComponent();
        Bind(TurnNavigatorEnabledProperty, this.GetResourceObservable(TurnNavigatorResource));
        _composer = Composer.Attach(ComposerCard, ComposerInput, AttachButton);
        // Tunnel, not bubble: TextBox's own class handler runs first on the bubbling route, where
        // it inserts the newline and marks Enter handled before any instance handler sees it.
        ComposerInput.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        FindInput.AddHandler(KeyDownEvent, OnFindKeyDown, RoutingStrategies.Tunnel);
        // Press and release both: a click's command runs on the release, in a later dispatcher turn
        // than the press, by which time a flag armed on the press alone has been released.
        ChatItems.AddHandler(PointerPressedEvent, OnReaderGesture, RoutingStrategies.Tunnel, handledEventsToo: true);
        ChatItems.AddHandler(PointerPressedEvent, OnSelectionMarginPressed, RoutingStrategies.Bubble);
        ChatItems.AddHandler(PointerMovedEvent, OnSelectionDrag, RoutingStrategies.Bubble, handledEventsToo: true);
        ChatItems.AddHandler(PointerMovedEvent, OnSelectionMove, RoutingStrategies.Bubble, handledEventsToo: true);
        ChatItems.AddHandler(PointerReleasedEvent, OnReaderGesture, RoutingStrategies.Tunnel, handledEventsToo: true);
        ChatItems.AddHandler(PointerReleasedEvent, OnSelectionDragEnded, RoutingStrategies.Tunnel, handledEventsToo: true);
        ChatItems.AddHandler(PointerWheelChangedEvent, OnReaderGesture, RoutingStrategies.Tunnel, handledEventsToo: true);
        ChatItems.AddHandler(PointerWheelChangedEvent, OnChatWheelChanged, RoutingStrategies.Tunnel);
        ChatItems.AddHandler(KeyDownEvent, OnReaderGesture, RoutingStrategies.Tunnel, handledEventsToo: true);
        // Bubble-only events: a tunnel registration for these never fires.
        ChatItems.AddHandler(ScrollGestureEvent, OnReaderGesture, RoutingStrategies.Bubble, handledEventsToo: true);
        ChatItems.AddHandler(Thumb.DragDeltaEvent, OnReaderGesture, RoutingStrategies.Bubble, handledEventsToo: true);
        ChatItems.AddHandler(Thumb.DragStartedEvent, OnChatThumbDrag, RoutingStrategies.Bubble, handledEventsToo: true);
        ChatItems.AddHandler(Thumb.DragDeltaEvent, OnChatThumbDrag, RoutingStrategies.Bubble, handledEventsToo: true);
        ChatItems.AddHandler(Thumb.DragCompletedEvent, OnChatThumbDrag, RoutingStrategies.Bubble, handledEventsToo: true);
        ChatTranscriptKeyboard.Attach(ChatItems);
        ReadingColumn = ChatReadingColumn.Attach(this, ChatItems, ComposerColumn);
        ComposerBand.AddHandler(PointerWheelChangedEvent, OnReaderGesture, RoutingStrategies.Tunnel, handledEventsToo: true);
        ComposerBand.AddHandler(PointerWheelChangedEvent, OnChatWheelChanged, RoutingStrategies.Tunnel);
        ComposerBand.SizeChanged += (_, _) => UpdateModernScrollInsets();
        ComposerBand.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) UpdateModernScrollInsets(); };
        HandoffOutcomeCard.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) UpdateModernScrollInsets(); };
        ChatConnectionBanner.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) UpdateModernScrollInsets(); };
        // The ScrollViewer is the list template's; it exists only once the list is first measured,
        // which for a surface built before its first layout is later than the first rows.
        ChatItems.TemplateApplied += (_, e) => {
            _tailPanel = e.NameScope.Find<ChatTailPanel>("ChatTail");
            var next = ChatItems.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            if (!ReferenceEquals(next, _scroll)) {
                RemoveTurnNavigator(restoreFocus: true);
                DropToggleAnchor();
                CancelSmoothScroll();
                _thumbDragging = false;
                _thumbFraction = null;
                if (_scroll is not null) _scroll.ScrollChanged -= OnScrollChanged;
                _scroll = next;
                _verticalScrollBar = null;
                if (_scroll is not null) _scroll.ScrollChanged += OnScrollChanged;
                ObserveTurnNavigator();
            }
            UpdateModernScrollInsets();
        };
    }

    void OnScalingChanged(object? sender, EventArgs e) =>
        (ChatItems.ItemsPanelRoot as ChatVirtualizingPanel)?.InvalidateReadingMeasurements();

    void OnRootClassesChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        UpdateModernScrollInsets();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
        base.OnPropertyChanged(change);
        if (change.Property == HeaderOverlapProperty) UpdateModernScrollInsets();
    }

    void UpdateModernScrollInsets() {
        var glass = _pointerRoot?.Classes.Contains(DesktopModernChrome.GlassClass) == true;
        Grid.SetRowSpan(ChatItems, glass ? 2 : 1);
        Grid.SetRowSpan(JumpToLatest, glass ? 2 : 1);
        var topOverlap = glass ? Math.Max(0, HeaderOverlap) : 0;
        var hasTopBanner = HandoffOutcomeCard.IsVisible || ChatConnectionBanner.IsVisible;
        Padding = hasTopBanner && topOverlap > 0 ? new Thickness(0, topOverlap, 0, 0) : default;
        var topInset = hasTopBanner ? 0 : topOverlap;
        var bottomInset = glass && ComposerBand.IsVisible ? Math.Max(0, ComposerBand.Bounds.Height) : 0;
        _effectiveTopInset = topInset;
        _effectiveBottomInset = bottomInset;
        if (_tailPanel is not null) {
            _tailPanel.TopInset = topInset;
            _tailPanel.BottomInset = bottomInset;
        }
        PlaceFloatingControls();
        ChatEmptyState.Margin = new Thickness(0, topInset, 0, bottomInset);
        _verticalScrollBar ??= _scroll?.GetVisualDescendants().OfType<ScrollBar>()
            .FirstOrDefault(sb => sb.Orientation == Avalonia.Layout.Orientation.Vertical && ReferenceEquals(sb.TemplatedParent, _scroll));
        if (_verticalScrollBar is not null) {
            var topBar = topInset > 0 ? topInset + 4 : 0;
            var bottomBar = bottomInset > 0 ? bottomInset + 4 : 0;
            if (_scroll is { Bounds.Height: > 64 } sv && topBar + bottomBar > sv.Bounds.Height - 48) {
                var scale = Math.Max(0, sv.Bounds.Height - 48) / (topBar + bottomBar);
                topBar *= scale;
                bottomBar *= scale;
            }
            _verticalScrollBar.Margin = new Thickness(0, topBar, 0, bottomBar);
        }
    }

    internal ChatReadingColumn ReadingColumn { get; }

    public static readonly StyledProperty<double> HeaderOverlapProperty =
        AvaloniaProperty.Register<ChatTabView, double>(nameof(HeaderOverlap));

    /// Vertical space occupied by the session header when the chat scrolls underneath it in Modern mode.
    public double HeaderOverlap {
        get => GetValue(HeaderOverlapProperty);
        set => SetValue(HeaderOverlapProperty, value);
    }

    /// Where a message's text bookmarks to, when it can.
    internal ChatBookmarks? BookmarksFor(Control text) =>
        DataContext is ChatTabViewModel { ShowsMarks: true } chat && text.DataContext is ChatItemViewModel ? chat.Bookmarks : null;

    internal Task? PendingIntakeForTesting => _composer.PendingIntakeForTesting;

    /// Paired with the visual tree rather than the constructor: a tab swap detaches and re-attaches
    /// the same view, and a behaviour disposed on the way out has to come back with it.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        ObserveTranscriptSelection();
        ObserveReadingPosition();
        ObserveSending();
        ObserveFind();
        ObserveTopics();
        RestoreFind();
        ObserveTurnNavigator();
        _pointerRoot = TopLevel.GetTopLevel(this);
        _pointerRoot?.AddHandler(PointerReleasedEvent, OnPrimaryReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        _pointerRoot?.AddHandler(PointerCaptureLostEvent, OnPrimaryCaptureLost, handledEventsToo: true);
        if (_pointerRoot is Window window) window.Deactivated += OnWindowDeactivated;
        if (_pointerRoot is not null) {
            _pointerRoot.ScalingChanged += OnScalingChanged;
            _pointerRoot.Classes.CollectionChanged += OnRootClassesChanged;
        }
        UpdateModernScrollInsets();
    }

    protected override void OnDataContextChanged(EventArgs e) {
        StopReadingPosition();
        // A navigator jump holds its reader off the tail without a position store too; that hold is per session.
        _holdRestoredPosition = false;
        DropToggleAnchor();
        CancelSmoothScroll();
        _thumbDragging = false;
        _thumbFraction = null;
        _readerGesture = false;
        _dragSelecting = false;
        _dragView = null;
        _selectedMarkdown.Clear();
        _primaryPointer = null;
        _tailDeferred = false;
        FollowTail = true;
        base.OnDataContextChanged(e);
        ObserveTranscriptSelection();
        ObserveReadingPosition();
        ObserveSending();
        ObserveFind();
        ObserveTopics();
        RestoreFind();
        ObserveTurnNavigator();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        RemoveTurnNavigator(restoreFocus: false);
        StopReadingPosition();
        DetachTranscriptSelection();
        DropToggleAnchor();
        CancelSmoothScroll();
        _thumbDragging = false;
        _thumbFraction = null;
        _dragSelecting = false;
        _dragView = null;
        _sendSubscription?.Dispose();
        _sendSubscription = null;
        if (_find is not null) _find.Navigated -= OnFindNavigated;
        _find = null;
        if (_topics is not null) _topics.Revealing -= OnTopicRevealing;
        _topics = null;
        _currentFindView?.SetCurrentFind(-1);
        _currentFindView = null;
        _primaryPointer = null;
        _tailDeferred = false;
        _pointerRoot?.RemoveHandler(PointerReleasedEvent, OnPrimaryReleased);
        _pointerRoot?.RemoveHandler(PointerCaptureLostEvent, OnPrimaryCaptureLost);
        if (_pointerRoot is Window window) window.Deactivated -= OnWindowDeactivated;
        if (_pointerRoot is not null) {
            _pointerRoot.ScalingChanged -= OnScalingChanged;
            _pointerRoot.Classes.CollectionChanged -= OnRootClassesChanged;
        }
        _pointerRoot = null;
        UpdateModernScrollInsets();
        base.OnDetachedFromVisualTree(e);
    }

    void ObserveSending() {
        _sendSubscription?.Dispose();
        _sendSubscription = DataContext is ChatTabViewModel vm
            ? new CompositeDisposable(
                Observable.FromEvent(h => vm.TurnSubmitted += h, h => vm.TurnSubmitted -= h).Subscribe(_ => ResumeFollowing()),
                Observable.FromEvent(h => vm.Drafted += h, h => vm.Drafted -= h).Subscribe(_ => FocusDraft()),
                vm.GroupInput is { } group
                    ? Observable.FromEvent(h => group.MentionRequested += h, h => group.MentionRequested -= h).Subscribe(_ => OpenMention())
                    : Disposable.Empty,
                vm.GroupInput is { Invite: { } invite } inviting
                    ? Observable.FromEvent<InviteMention>(h => inviting.InviteRequested += h, h => inviting.InviteRequested -= h)
                        .Subscribe(row => OpenInvite(vm, invite, row))
                    : Disposable.Empty)
            : null;
    }

    /// The Invite panel over the composer, for the harness an @ named; the composer's text is its ask once confirmed.
    /// Posted, after the picker hands focus back.
    void OpenInvite(ChatTabViewModel vm, InviteChoicesViewModel invite, InviteMention row) => Dispatcher.UIThread.Post(() => {
        invite.PrepareAsk(row.Vendor, () => vm.ComposerText, sent => {
            if (vm.ComposerText == sent) vm.ComposerText = "";
        });
        var flyout = new Flyout { Content = new InviteGuestView { DataContext = invite }, Placement = PlacementMode.TopEdgeAlignedLeft };
        flyout.FlyoutPresenterClasses.Add("kcapPanel");
        flyout.ShowAt(ComposerInput);
    }, DispatcherPriority.Input);

    /// Types an "@" at the caret, which opens the participant picker there. Posted like a draft, after the menu hands focus back.
    void OpenMention() => Dispatcher.UIThread.Post(() => {
        ComposerInput.Focus();
        var text = ComposerInput.Text ?? "";
        var caret = Math.Clamp(ComposerInput.CaretIndex, 0, text.Length);
        var mention = caret > 0 && !char.IsWhiteSpace(text[caret - 1]) ? " @" : "@";
        ComposerInput.Text = text[..caret] + mention + text[caret..];
        ComposerInput.CaretIndex = caret + mention.Length;
    }, DispatcherPriority.Input);

    void OnClearPointerClick(object? sender, RoutedEventArgs e) {
        (DataContext as ChatTabViewModel)?.GroupInput?.ClearPointer();
        ComposerInput.Focus();
    }

    // Posted, so a draft made from a menu is focused after the menu hands focus back.
    void FocusDraft() => Dispatcher.UIThread.Post(() => {
        ComposerInput.Focus();
        ComposerInput.CaretIndex = ComposerInput.Text?.Length ?? 0;
    }, DispatcherPriority.Input);

    void ResumeFollowing() {
        if (ObservesReading) ReadingNavigation();
        ClearTranscriptSelection();
        DropToggleAnchor();
        CancelSmoothScroll();
        _thumbDragging = false;
        _thumbFraction = null;
        _readerGesture = false;
        _dragSelecting = false;
        _dragView = null;
        _primaryPointer = null;
        _tailDeferred = false;
        foreach (var markdown in _selectedMarkdown.ToArray()) markdown.ClearSelection();
        FollowTail = true;
        EnsureChatScroll();
        _scroll?.ScrollToEnd();
        RefreshJumpToLatest();
    }

    internal int ListInputVersion { get; private set; }
    internal bool IsSmoothScrolling => _smoothFrameQueued || Math.Abs(_smoothRemaining) > 0.5;
    internal bool CanPreserveReadingPosition => !FollowTail && _anchorItem is null && _thumbFraction is null;
    internal bool ShouldAnchorReadingLayout => CanPreserveReadingPosition || ListTextBoxOwnsFocus();

    void OnReaderGesture(object? sender, RoutedEventArgs e) {
        if (e is PointerPressedEventArgs pressed && _primaryPointer is null
            && pressed.GetCurrentPoint(ChatItems).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed)
            _primaryPointer = pressed.Pointer;
        ListInputVersion++;
        // A TextBox in the list (Other…, free-text) is editing, not reading: arming follow-tail
        // would ScrollToEnd and recycle its virtualizing row, which drops the caret.
        if (OriginatesFromTextBox(e)) {
            CancelSmoothScroll();
            return;
        }
        if (e.RoutedEvent == PointerWheelChangedEvent || e.RoutedEvent == ScrollGestureEvent) DropToggleAnchor();
        if (e.RoutedEvent == PointerWheelChangedEvent || e.RoutedEvent == ScrollGestureEvent || e is KeyEventArgs)
            (DataContext as ChatTabViewModel)?.Topics.ReleaseCurrent();
        if (e.RoutedEvent == PointerWheelChangedEvent || e.RoutedEvent == ScrollGestureEvent || e is KeyEventArgs) _thumbFraction = null;
        if (e.RoutedEvent == ScrollGestureEvent || e.RoutedEvent == PointerPressedEvent || e is KeyEventArgs) CancelSmoothScroll();
        // A press, or Enter or Space, inside a pending card is answering it — an option, Next, a step
        // chip — and the card then changes its own height in this layout pass. Read as the reader
        // scrolling up, that would stop following exactly when the next question lands below the
        // fold. Any other key stays the reader's: Page Up from a focused option pages the list.
        if (IsActivation(e) && OriginatesFromPendingCard(e)) return;
        if (ObservesReading) OnReadingNavigation(e);
        if (e.RoutedEvent == PointerPressedEvent) CaptureToggleAnchor(e.Source);
        if (_readerGesture) return;
        _readerGesture = true;
        Dispatcher.UIThread.Post(() => {
            _readerGesture = false;
            RefreshSelectionFollowTail();
        }, DispatcherPriority.Background);
    }

    void OnPrimaryReleased(object? sender, PointerReleasedEventArgs e) {
        if (ReferenceEquals(e.Pointer, _primaryPointer) && e.InitialPressMouseButton == MouseButton.Left)
            CompletePrimaryPress();
    }

    void OnPrimaryCaptureLost(object? sender, PointerCaptureLostEventArgs e) {
        if (ReferenceEquals(e.Pointer, _primaryPointer)) CompletePrimaryPress();
    }

    void OnWindowDeactivated(object? sender, EventArgs e) {
        EndTranscriptDrag();
        CompletePrimaryPress();
    }

    void CompletePrimaryPress() {
        _primaryPointer = null;
        _dragSelecting = false;
        if (!_tailDeferred) return;
        _tailDeferred = false;
        var context = DataContext;
        Dispatcher.UIThread.Post(() => {
            if (PrimaryDown || !FollowTail || _dragSelecting || _anchorItem is not null
                || _thumbFraction is not null || ListTextBoxOwnsFocus()
                || SelectionHeld() || !ReferenceEquals(context, DataContext) || _pointerRoot is null) return;
            _scroll?.ScrollToEnd();
        }, DispatcherPriority.Background);
    }

    void OnChatWheelChanged(object? sender, PointerWheelEventArgs e) {
        if (e.Handled || e.KeyModifiers != KeyModifiers.None || OriginatesFromTextBox(e)) return;
        EnsureChatScroll();
        if (_scroll is null) return;
        if (InnerScrollUnder(e) is { } inner) {
            // An inner viewer keeps the wheel even at its end, so a flick's momentum does not carry on into the chat.
            CancelSmoothScroll();
            if (!CanScrollToward(inner, e.Delta.Y)) e.Handled = true;
            return;
        }
        var delta = -e.Delta.Y * WheelStep;
        if (Math.Abs(delta) < 0.01) return;
        e.Handled = true;
        if (_turnNavigator is not null && Services.ReducedMotion.IsOn) {
            CancelSmoothScroll();
            _smoothRemaining = delta;
            StepSmoothScroll(1);
        } else StartSmoothScroll(delta);
    }

    void StartSmoothScroll(double delta) {
        if (_scroll is null) return;
        if (Math.Sign(delta) != Math.Sign(_smoothRemaining)) _smoothRemaining = 0;
        _smoothRemaining += delta;
        StepSmoothScroll(0.28);
        QueueSmoothFrame();
    }

    void QueueSmoothFrame() {
        if (_smoothFrameQueued || Math.Abs(_smoothRemaining) <= 0.5) return;
        if (TopLevel.GetTopLevel(this) is not { } top) {
            StepSmoothScroll(1);
            return;
        }
        _smoothFrameQueued = true;
        RequestSmoothFrame(top, OnSmoothScrollFrame);
    }

    /// The render loop stamps frames with wall-clock time and ticks on its own timer, so a test
    /// that asserts on the curve supplies the frames and their timestamps itself.
    internal Action<TopLevel, Action<TimeSpan>> RequestSmoothFrame { get; set; } =
        static (top, frame) => top.RequestAnimationFrame(frame);

    void OnSmoothScrollFrame(TimeSpan timestamp) {
        _smoothFrameQueued = false;
        if (_scroll is null || Math.Abs(_smoothRemaining) <= 0.5) {
            _smoothRemaining = 0;
            _lastSmoothFrame = default;
            return;
        }
        var dt = _lastSmoothFrame == default ? 1.0 / 120.0 : Math.Clamp((timestamp - _lastSmoothFrame).TotalSeconds, 1.0 / 240.0, 0.05);
        _lastSmoothFrame = timestamp;
        var fraction = Math.Abs(_smoothRemaining) < 1.5 ? 1.0 : 1.0 - Math.Pow(0.5, dt / SmoothHalfLifeSeconds);
        StepSmoothScroll(fraction);
        if (Math.Abs(_smoothRemaining) > 0.5) QueueSmoothFrame();
        else _lastSmoothFrame = default;
    }

    void StepSmoothScroll(double fraction) {
        if (_scroll is null) return;
        var step = fraction >= 1.0 ? _smoothRemaining : _smoothRemaining * fraction;
        _smoothRemaining -= step;
        if (Math.Abs(_smoothRemaining) <= 0.5) {
            step += _smoothRemaining;
            _smoothRemaining = 0;
        }
        var max = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        var next = Math.Clamp(_scroll.Offset.Y + step, 0, max);
        var moved = next - _scroll.Offset.Y;
        if (Math.Abs(moved) < 0.01 && Math.Sign(step) == Math.Sign(_smoothRemaining)) {
            _smoothRemaining = 0;
            _lastSmoothFrame = default;
        }
        var wasGesture = _readerGesture;
        _readerGesture = true;
        _scroll.Offset = new Vector(_scroll.Offset.X, next);
        if (!wasGesture) Dispatcher.UIThread.Post(() => _readerGesture = false, DispatcherPriority.Background);
    }

    void CancelSmoothScroll() {
        _smoothRemaining = 0;
        _lastSmoothFrame = default;
    }

    // A markdown row hosts a ScrollViewer whose scrolling is disabled; only one with somewhere to
    // scroll owns the wheel.
    ScrollViewer? InnerScrollUnder(PointerWheelEventArgs e) {
        if (e.Source is not Visual visual) return null;
        foreach (var inner in visual.GetSelfAndVisualAncestors().OfType<ScrollViewer>()) {
            if (ReferenceEquals(inner, _scroll)) return null;
            if (inner.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled) continue;
            if (inner.Extent.Height - inner.Viewport.Height > 1) return inner;
        }
        return null;
    }

    static bool CanScrollToward(ScrollViewer inner, double wheelDeltaY) {
        var range = inner.Extent.Height - inner.Viewport.Height;
        return wheelDeltaY > 0 ? inner.Offset.Y > 0.5 : inner.Offset.Y < range - 0.5;
    }

    void OnChatThumbDrag(object? sender, RoutedEventArgs e) {
        if (_scroll is null || e.Source is not Thumb thumb
            || !ReferenceEquals(thumb.FindAncestorOfType<ScrollBar>()?.TemplatedParent, _scroll)) return;
        if (e.RoutedEvent == Thumb.DragCompletedEvent) {
            _thumbDragging = false;
            Dispatcher.UIThread.Post(() => {
                if (!_thumbDragging) _thumbFraction = null;
            }, DispatcherPriority.Background);
            return;
        }
        if (e.RoutedEvent == Thumb.DragStartedEvent) {
            _thumbDragging = true;
            CancelSmoothScroll();
            DropToggleAnchor();
        }
        var range = _scroll.Extent.Height - _scroll.Viewport.Height;
        if (range > 0) _thumbFraction = Math.Clamp(_scroll.Offset.Y / range, 0, 1);
    }

    async void OnCopyLinkClick(object? sender, RoutedEventArgs e) {
        if (sender is not Control { Tag: string { Length: > 0 } url } control) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try {
            await clipboard.SetTextAsync(url);
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: copy link failed: {ex.Message}");
            return;
        }
        ToolTip.SetTip(control, "Copied");
        ToolTip.SetIsOpen(control, true);
        LiveAnnouncer.Polite(control, "Copied");
    }

    // Set before the menu hides: hidden, a row leaves the tree and its bindings let go.
    void OnSendModeClick(object? sender, RoutedEventArgs e) {
        if (DataContext is ChatTabViewModel vm && sender is Button { Tag: ChatSendMode mode }) vm.SendMode = mode;
        SendModeButton.Flyout?.Hide();
    }

    // Click is raised before the command flips the group, so a keyboard toggle (no pointer press
    // ahead of it) can still take its anchor here.
    // The path sits inside the row's toggle; a handled press keeps the toggle from expanding it.
    void OnToolPathPressed(object? sender, PointerPressedEventArgs e) {
        if (sender is not Control { DataContext: ToolCallItem { CanOpenFile: true } } control
            || !e.GetCurrentPoint(control).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
    }

    void OnToolPathReleased(object? sender, PointerReleasedEventArgs e) {
        if (sender is not Control { DataContext: ToolCallItem { CanOpenFile: true } item } control
            || e.InitialPressMouseButton != MouseButton.Left) return;
        e.Handled = true;
        if (!control.Bounds.Contains(e.GetPosition(control.Parent as Visual ?? control))) {
            DropToggleAnchor();
            return;
        }
        item.RequestOpenFile();
        HoldRowForWarning(control);
    }

    void OnToolOpenFileClick(object? sender, RoutedEventArgs e) {
        if (sender is not Control { DataContext: ToolCallItem item } control) return;
        item.RequestOpenFile();
        HoldRowForWarning(control);
    }

    // The warning grows the row the way a toggle does, so the reading position is held the same way.
    void HoldRowForWarning(Control source) {
        FollowTail = false;
        CancelSmoothScroll();
        if (_anchorItem is null) CaptureToggleAnchor(source);
        ArmToggleRestore();
    }

    void OnToolOpenConfirmClick(object? sender, RoutedEventArgs e) {
        if (sender is Control { DataContext: ToolCallItem item }) item.ConfirmOpenFile();
    }

    void OnToolOpenCancelClick(object? sender, RoutedEventArgs e) {
        if (sender is Control { DataContext: ToolCallItem item }) item.CancelOpenFile();
    }

    void OnToolSummaryClick(object? sender, RoutedEventArgs e) => KeepToggleInPlace(sender);

    /// Holds a fold or topic toggle under the pointer while the rows above it change.
    internal void KeepToggleInPlace(object? sender) {
        EnsureChatScroll();
        // A topic unfolding at the bottom of the chat keeps the chat at the bottom, as new rows would.
        if (sender is Control { DataContext: ChatTopicItem } && _scroll is { } scroll
            && scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - BottomTolerance) {
            FollowTail = true;
            CancelSmoothScroll();
            DropToggleAnchor();
            Dispatcher.UIThread.Post(() => _scroll?.ScrollToEnd(), DispatcherPriority.Background);
            return;
        }
        FollowTail = false;
        CancelSmoothScroll();
        if (_anchorItem is null) CaptureToggleAnchor(sender);
        ArmToggleRestore();
    }

    internal void ShowingAtTop(ChatItemViewModel? row) => (DataContext as ChatTabViewModel)?.Topics.ShowingAtTop(row);

    void OnTopicNameClick(object? sender, RoutedEventArgs e) {
        e.Handled = true;
        if (sender is Button { DataContext: ChatTopicItem topic }) topic.IsRenaming = true;
    }

    void OnTopicNameFieldChanged(object? sender, AvaloniaPropertyChangedEventArgs e) {
        if (e.Property != IsVisibleProperty || sender is not TextBox { IsVisible: true } field) return;
        Dispatcher.UIThread.Post(() => {
            field.Focus();
            field.SelectAll();
        });
    }

    // The field sits inside the topic's fold button, which would take Enter and Space as a click.
    // Handling Space also stops the platform sending its text, so the field types it itself.
    void OnTopicNameKeyDown(object? sender, KeyEventArgs e) {
        if (sender is not TextBox { DataContext: ChatTopicItem topic } field
            || e.Key is not (Key.Enter or Key.Space or Key.Escape)) return;
        e.Handled = true;
        if (e.Key == Key.Enter) topic.Rename(field.Text);
        else if (e.Key == Key.Escape) topic.IsRenaming = false;
        else field.SelectedText = " ";
    }

    void OnTopicNameLostFocus(object? sender, RoutedEventArgs e) {
        if (sender is TextBox { DataContext: ChatTopicItem { IsRenaming: true } topic } field) topic.Rename(field.Text);
    }

    void OnToolRowGotFocus(object? sender, FocusChangedEventArgs e) {
        if (e.NavigationMethod is not (NavigationMethod.Tab or NavigationMethod.Directional)
            || sender is not Button { DataContext: ToolCallItem } button
            || !ReferenceEquals(e.Source, button)) return;
        EnsureChatScroll();
        if (_scroll is null || button.TranslatePoint(default, _scroll) is not { } point) return;
        var findBottom = FindBar.IsVisible ? FindBar.Bounds.Bottom + 8 : 0;
        var clearTop = Math.Max(_effectiveTopInset, findBottom);
        var clearBottom = Math.Max(clearTop + 24, _scroll.Viewport.Height - _effectiveBottomInset);
        if (point.Y >= clearTop && point.Y + button.Bounds.Height <= clearBottom) return;
        // Chat disables automatic focus scrolling, and BringIntoView counts the band under a Modern
        // header or composer as visible, so a keyboard-focused toggle is placed in the clear band here.
        FollowTail = false;
        CancelSmoothScroll();
        DropToggleAnchor();
        var delta = point.Y < clearTop
            ? point.Y - clearTop - 8
            : (point.Y + button.Bounds.Height) - clearBottom + 8;
        var maxOffset = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        _scroll.Offset = new Vector(_scroll.Offset.X, Math.Clamp(_scroll.Offset.Y + delta, 0, maxOffset));
    }

    void CaptureToggleAnchor(object? source) {
        EnsureChatScroll();
        if (_scroll is null || ToolSummaryOf(source) is not { } summary) return;
        if (summary.TranslatePoint(new Point(0, 0), _scroll) is not { } point) return;
        _anchorItem = summary.DataContext;
        _anchorSummary = summary;
        _anchorY = point.Y;
    }

    void EnsureChatScroll() {
        if (_scroll is not null) return;
        _scroll = ChatItems.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (_scroll is not null) _scroll.ScrollChanged += OnScrollChanged;
    }

    void ArmToggleRestore() {
        if (_scroll is null || _anchorItem is null) return;
        _anchorPasses = 8;
        _anchorLaidOut = false;
        _scroll.LayoutUpdated -= OnAnchorLayout;
        _scroll.LayoutUpdated += OnAnchorLayout;
        Dispatcher.UIThread.Post(() => {
            // Measured before the change is laid out, the row has not moved yet, which would
            // read as already restored and let the anchor go.
            ChatItems.UpdateLayout();
            _anchorLaidOut = true;
            RestoreToggleAnchor();
        }, DispatcherPriority.Render);
    }

    void OnAnchorLayout(object? sender, EventArgs e) {
        if (_restoringAnchor) return;
        _anchorLaidOut = true;
        RestoreToggleAnchor();
    }

    void RestoreToggleAnchor() {
        if (_scroll is null || _anchorItem is null) return;
        var summary = ToolSummaryFor(_anchorItem);
        if (summary is null) {
            if (!_anchorLaidOut) {
                FinishIfExhausted();
                return;
            }
            RealizeAnchor();
            summary = ToolSummaryFor(_anchorItem);
        }
        if (summary?.TranslatePoint(new Point(0, 0), _scroll) is not { } after) {
            FinishIfExhausted();
            return;
        }
        var delta = after.Y - _anchorY;
        if (Math.Abs(delta) < 0.5) {
            DropToggleAnchor();
            return;
        }
        _restoringAnchor = true;
        _scroll.Offset = new Vector(_scroll.Offset.X, _scroll.Offset.Y + delta);
        _restoringAnchor = false;
        FinishIfExhausted();
    }

    void FinishIfExhausted() {
        if (--_anchorPasses > 0) return;
        DropToggleAnchor();
    }

    void DropToggleAnchor() {
        if (_scroll is not null) _scroll.LayoutUpdated -= OnAnchorLayout;
        _anchorItem = null;
        _anchorSummary = null;
        _anchorPasses = 0;
        _anchorLaidOut = false;
    }

    void RealizeAnchor() {
        if (_anchorItem is null || ChatItems.Items is null) return;
        var index = 0;
        foreach (var item in ChatItems.Items) {
            if (ReferenceEquals(item, _anchorItem)) {
                ChatItems.ScrollIntoView(index);
                ChatItems.UpdateLayout();
                return;
            }
            index++;
        }
    }

    Button? ToolSummaryFor(object item) {
        if (_anchorSummary is { } cached && ReferenceEquals(cached.DataContext, item)
            && cached.GetVisualAncestors().Any(ancestor => ReferenceEquals(ancestor, ChatItems))) return cached;
        // A reply's topic toggle marks its first message but sits after its last row.
        var own = ChatItems.ContainerFromItem(item);
        _anchorSummary = (own is null ? [] : new[] { own }).Concat(ChatItems.GetRealizedContainers())
            .SelectMany(container => container.GetVisualDescendants().OfType<Button>())
            .FirstOrDefault(button => KeepsPlace(button) && ReferenceEquals(button.DataContext, item));
        return _anchorSummary;
    }

    static Button? ToolSummaryOf(object? source) {
        if (source is Button button && KeepsPlace(button)) return button;
        return source is Visual visual ? visual.GetVisualAncestors().OfType<Button>().FirstOrDefault(KeepsPlace) : null;
    }

    // A message's topic toggle adds or drops the header above it, and stays under the pointer like a
    // fold button so a second click undoes the first.
    static bool KeepsPlace(Button button) => button.Classes.Contains("toolSummary") || button.Classes.Contains("topicHere");

    /// The viewport is in or near the space held for history not loaded yet; a restore still landing is not the reader there.
    internal void RequestEarlierRows(bool far) {
        if (_readingPending || _readingApplying) return;
        (DataContext as ChatTabViewModel)?.RequestOlder(far);
    }

    void OnScrollChanged(object? sender, ScrollChangedEventArgs e) {
        if (_readingPending || _readingApplying) return;
        if (_readingKey is not null) QueueReadingCapture();
        if (ChatItems.ItemsPanelRoot is ChatVirtualizingPanel { ReadingLayoutAnchorPending: true }) return;
        // Only the reader's own scrolling asks for older rows as it nears them: the offset an insertion moves
        // is still near the top until the panel shifts it. A transcript shorter than the view pages until it fills.
        var held = ChatItems.ItemsPanelRoot as ChatVirtualizingPanel;
        if (sender is ScrollViewer reading
            && (held is { Reserve: > 0 } ? held.NearsUnloaded : reading.Offset.Y <= reading.Viewport.Height)
            && (_readerGesture || reading.Extent.Height <= reading.Viewport.Height)
            && DataContext is ChatTabViewModel { Items.Count: > 0 } chat) chat.RequestOlder(held?.FarAboveRows == true);
        if (_restoringAnchor || _anchorItem is not null) return;
        if (sender is not ScrollViewer scroll) return;
        // A dragged thumb owns its position even when discovering row heights changes the range.
        if (_thumbFraction is { } fraction) {
            var range = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
            var target = fraction * range;
            FollowTail = range - target <= BottomTolerance && !HasTranscriptSelection;
            if (Math.Abs(scroll.Offset.Y - target) > 0.5) scroll.Offset = new Vector(scroll.Offset.X, target);
            return;
        }
        if (ListTextBoxOwnsFocus()) return;
        if (IsSmoothScrolling && _smoothRemaining < -0.5) {
            FollowTail = false;
            return;
        }
        var atBottom = scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - BottomTolerance;
        // Returning to the estimated end can measure new rows and grow the extent in the
        // same layout pass. That still counts as the reader returning to the bottom.
        var reachedEstimatedEnd = e.OffsetDelta.Y > 0 && e.ExtentDelta.Y > 0
            && ChatItems.ItemsPanelRoot is ChatVirtualizingPanel { MeasuredAtEstimatedEnd: true };
        var extentOnlyWhilePressed = PrimaryDown && FollowTail
            && e.ExtentDelta.Y > 0 && Math.Abs(e.OffsetDelta.Y) <= 0.5;
        FollowTail = !_holdRestoredPosition && !SelectionHeld() && (extentOnlyWhilePressed
            || (_readerGesture ? atBottom || reachedEstimatedEnd : FollowTail || atBottom || reachedEstimatedEnd));
        if (FollowTail && !atBottom) {
            if (PrimaryDown) _tailDeferred = true;
            else scroll.ScrollToEnd();
        }
    }

    void OnSelectionMarginPressed(object? sender, PointerPressedEventArgs e) {
        // A press the transcript range armed already snaps to the row's nearest text.
        if (e.Handled || _rangePress is not null || OriginatesFromMarkdown(e)) return;
        // Row padding is outside MarkdownView's event route, but shares its text line's Y.
        foreach (var view in ChatItems.GetVisualDescendants().OfType<MarkdownView>())
            if (view.IsEffectivelyVisible && view.TryStartSelectionFromLeft(e)) return;
    }

    void OnSelectionDrag(object? sender, PointerEventArgs e) {
        if (_rangePointer is not null) return;
        EnsureChatScroll();
        if (_scroll is null) return;
        if (!e.GetCurrentPoint(ChatItems).Properties.IsLeftButtonPressed || OriginatesFromTextBox(e)) {
            _dragSelecting = false;
            return;
        }
        if (e.Source is not Visual visual) return;
        var view = visual.GetSelfAndVisualAncestors().OfType<MarkdownView>().FirstOrDefault();
        if (!_dragSelecting) {
            if (view is not { IsSelecting: true }) return;
            _dragView = view;
            _dragSelecting = true;
        } else if (view is { IsSelecting: true }) {
            _dragView = view;
        }
        if (_dragView is { HasSelection: true }) FollowTail = false;
        _dragInScroll = e.GetPosition(_scroll);
        QueueEdgeScroll();
    }

    void OnSelectionDragEnded(object? sender, RoutedEventArgs e) => _dragSelecting = false;

    void QueueEdgeScroll() {
        if (_edgeScrollQueued || !_dragSelecting || _scroll is null) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        _edgeScrollQueued = true;
        top.RequestAnimationFrame(_ => {
            _edgeScrollQueued = false;
            if (_dragSelecting) StepEdgeScroll();
        });
    }

    void StepEdgeScroll() {
        if (_scroll is null || !_dragSelecting) return;
        const double edge = 28;
        const double step = 18;
        var y = _dragInScroll.Y;
        var height = _scroll.Viewport.Height;
        var delta = y < _effectiveTopInset + edge ? -step : y > height - _effectiveBottomInset - edge ? step : 0.0;
        if (Math.Abs(delta) < 0.01) return;
        var max = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        var next = Math.Clamp(_scroll.Offset.Y + delta, 0, max);
        if (Math.Abs(next - _scroll.Offset.Y) > 0.5) {
            var wasGesture = _readerGesture;
            _readerGesture = true;
            _scroll.Offset = new Vector(_scroll.Offset.X, next);
            if (!wasGesture) Dispatcher.UIThread.Post(() => _readerGesture = false, DispatcherPriority.Background);
        }
        if (_rangePointer is not null) ExtendTranscriptDrag(_dragInScroll);
        else if (_dragView?.TranslatePoint(default, _scroll) is { } origin) {
            _dragView.ExtendSelection(new Point(_dragInScroll.X - origin.X, _dragInScroll.Y - origin.Y));
            if (_dragView.HasSelection) FollowTail = false;
        }
        QueueEdgeScroll();
    }

    void OnSelectionMove(object? sender, PointerEventArgs e) {
        if (!e.GetCurrentPoint(ChatItems).Properties.IsLeftButtonPressed || !OriginatesFromMarkdown(e)) return;
        RefreshSelectionFollowTail();
    }

    void RefreshSelectionFollowTail() {
        if (SelectionHeld()) {
            FollowTail = false;
            return;
        }
        if (_readingPending || _readingApplying || _holdRestoredPosition || _scroll is null || _anchorItem is not null || _thumbFraction is not null
            || IsSmoothScrolling || ListTextBoxOwnsFocus()) return;
        if (_scroll.Offset.Y + _scroll.Viewport.Height >= _scroll.Extent.Height - BottomTolerance)
            FollowTail = true;
    }

    internal void UpdateSelection(MarkdownView view) {
        if (view.HasLocalSelection) {
            _selectedMarkdown.Add(view);
            if (view.IsEffectivelyVisible) FollowTail = false;
        } else RemoveSelection(view);
    }

    internal void RemoveSelection(MarkdownView view) {
        if (_selectedMarkdown.Remove(view)) RefreshSelectionFollowTail();
    }

    internal Visual? CapturedTranscriptElement => _primaryPointer?.Captured as Visual;

    internal void ReleaseRecycledMarkdown(MarkdownView view) {
        if (_dragView == view) {
            _dragView = null;
            _dragSelecting = false;
        }
        if (_currentFindView == view) _currentFindView = null;
    }

    bool SelectionHeld() => HasTranscriptSelection || _rangePointer is not null
        || _selectedMarkdown.Any(static view => view.IsEffectivelyVisible);

    static bool OriginatesFromMarkdown(RoutedEventArgs e) =>
        e.Source is Visual visual && visual.GetSelfAndVisualAncestors().OfType<MarkdownView>().Any();

    static bool OriginatesFromTextBox(RoutedEventArgs e) =>
        e.Source is Visual visual && (visual is TextBox || visual.GetVisualAncestors().OfType<TextBox>().Any());

    static bool IsActivation(RoutedEventArgs e) =>
        e.RoutedEvent == PointerPressedEvent || e.RoutedEvent == PointerReleasedEvent
        || e is KeyEventArgs { Key: Key.Enter or Key.Space };

    static bool OriginatesFromPendingCard(RoutedEventArgs e) =>
        e.Source is Visual visual && visual.GetSelfAndVisualAncestors().OfType<StyledElement>().Any(s => s.Classes.Contains("pendingCard"));

    bool ListTextBoxOwnsFocus() {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox box) return false;
        return box.GetVisualAncestors().OfType<ItemsControl>().Any(c => ReferenceEquals(c, ChatItems));
    }

    /// The composer wraps, so the rendered rows, not the newlines, say whether the caret has a row
    /// above or below it; the newline count stands in only before the box has a text presenter.
    (int Line, int Lines) ComposerCaretLine() {
        var text = ComposerInput.Text ?? "";
        var caret = Math.Clamp(ComposerInput.CaretIndex, 0, text.Length);
        var layout = _composer.Presenter?.TextLayout;
        if (layout is { TextLines.Count: > 0 })
            return (layout.GetLineIndexFromCharacterIndex(caret, false), layout.TextLines.Count);
        return (text.AsSpan(0, caret).Count('\n'), text.AsSpan().Count('\n') + 1);
    }

    /// A bare Enter is always consumed — it sends when the composer can send, and otherwise does
    /// nothing, leaving the text and the hint that says why. Shift+Enter falls through to the
    /// TextBox's own newline. ↑/↓ follow <see cref="ComposerArrowKey.Decide"/>. An older recall
    /// leaves the caret at the start and a newer one at the end, so a repeated key walks history
    /// one entry per press.
    void OnComposerKeyDown(object? sender, KeyEventArgs e) {
        if (_composer.IsComposing) {
            // The input method owns keys during preedit: Enter commits its candidate, never the draft.
            if (e.Key == Key.Enter) e.Handled = true;
            return;
        }
        if (e.Key is Key.PageUp or Key.PageDown && e.KeyModifiers == KeyModifiers.None) {
            if (PageTranscript(e.Key == Key.PageUp)) e.Handled = true;
            return;
        }
        if (e.Key is Key.Up or Key.Down && e.KeyModifiers == KeyModifiers.None) {
            if (DataContext is not ChatTabViewModel tab || ComposerInput.SelectionStart != ComposerInput.SelectionEnd) return;
            var (line, lines) = ComposerCaretLine();
            var length = ComposerInput.Text?.Length ?? 0;
            var caret = Math.Clamp(ComposerInput.CaretIndex, 0, length);
            switch (ComposerArrowKey.Decide(e.Key == Key.Up, caret, length, line, lines, _composer.IsComposing)) {
                case ComposerArrowAction.MoveToStart:
                    ComposerInput.CaretIndex = 0;
                    break;
                case ComposerArrowAction.MoveToEnd:
                    ComposerInput.CaretIndex = length;
                    break;
                case ComposerArrowAction.RecallOlder when tab.RecallOlder():
                    ComposerInput.CaretIndex = 0;
                    break;
                case ComposerArrowAction.RecallNewer when tab.RecallNewer():
                    ComposerInput.CaretIndex = ComposerInput.Text?.Length ?? 0;
                    break;
                default:
                    return;
            }
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        e.Handled = true;
        if (DataContext is ChatTabViewModel vm && ((ICommand)vm.SendCommand).CanExecute(null))
            vm.SendCommand.Execute().Subscribe();
    }

    /// Page Up/Down typed in the composer page the transcript as the reader's own move, so
    /// following stops where they paged and resumes once they page back to the bottom.
    bool PageTranscript(bool up) {
        if (ObservesReading) ReadingNavigation();
        EnsureChatScroll();
        if (_scroll is null) return false;
        DropToggleAnchor();
        _thumbFraction = null;
        CancelSmoothScroll();
        var wasGesture = _readerGesture;
        _readerGesture = true;
        // At the top, Page Up asks for earlier history, as scrolling there does.
        if (up && _scroll.Offset.Y <= BottomTolerance && DataContext is ChatTabViewModel { Items.Count: > 0 } chat)
            chat.RequestOlder();
        if (_effectiveTopInset <= 0 && _effectiveBottomInset <= 0) {
            if (up) _scroll.PageUp();
            else _scroll.PageDown();
        } else {
            // A page is what the reader can see between a Modern header and composer, not the whole viewport.
            var page = Math.Max(24, _scroll.Viewport.Height - _effectiveTopInset - _effectiveBottomInset);
            var max = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
            _scroll.Offset = new Vector(_scroll.Offset.X, Math.Clamp(_scroll.Offset.Y + (up ? -page : page), 0, max));
        }
        if (!wasGesture) Dispatcher.UIThread.Post(() => {
            _readerGesture = false;
            RefreshSelectionFollowTail();
        }, DispatcherPriority.Background);
        return true;
    }

    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None || OriginatesFromPendingCard(e)) return;
        // A composer Escape stops here even with nothing to interrupt, so an ancestor's Escape
        // binding never fires while the user is typing.
        // Escape during preedit cancels the candidate, never the turn.
        var fromComposer = e.Source is Visual source && (source == ComposerInput || ComposerInput.IsVisualAncestorOf(source));
        if (fromComposer && _composer.IsComposing || TryInterrupt() || fromComposer) e.Handled = true;
    }

    bool TryInterrupt() {
        if (DataContext is not ChatTabViewModel { CanInterruptWithEscape: true } chat
            || !((ICommand)chat.InterruptCommand).CanExecute(null)) return false;
        chat.InterruptCommand.Execute().Subscribe();
        return true;
    }

    void OnComposerOverflowChanged(object? sender, ScrollChangedEventArgs e) => ComposerOverflow.Update(sender, e);

    void OnComposerMoreOpened(object? sender, EventArgs e) => ComposerMoreInterrupt.Focus(NavigationMethod.Tab);

    void OnComposerMoreInterrupt(object? sender, RoutedEventArgs e) {
        // Closing detaches the row and clears its command binding before Button invokes it.
        Dispatcher.UIThread.Post(() => ComposerMoreButton.Flyout?.Hide());
    }

    /// Send and the feedback row's recovery leave the caret in the draft, so typing carries on.
    void OnComposerActionClick(object? sender, RoutedEventArgs e) => ComposerInput.Focus();

    void OnComposerColumnSizeChanged(object? sender, SizeChangedEventArgs e) {
        if (e.WidthChanged) UpdateComposerSize();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e) {
        base.OnSizeChanged(e);
        UpdateComposerSize();
    }

    /// A short window caps the draft and the regions above it lower; a narrow pane folds Interrupt
    /// into More, so Send and the draft keep their room.
    void UpdateComposerSize() {
        var narrow = ComposerColumn.Bounds.Width is > 0 and < NarrowComposerWidth;
        if (!narrow && Classes.Contains("narrowComposer")) ComposerMoreButton.Flyout?.Hide();
        Classes.Set("shortComposer", Bounds.Height is > 0 and < ShortComposerHeight);
        Classes.Set("narrowComposer", narrow);
    }

    const double NarrowComposerWidth = 360;
    const double ShortComposerHeight = 430;

    /// The hand-off composer stands in for this one once the session has ended.
    public void FocusComposer() {
        if (HandoffComposer.IsEffectivelyVisible) HandoffComposer.FocusComposer();
        else ComposerInput.Focus();
    }

    /// Focuses the composer, or the transcript when the session takes no input; false if neither took focus.
    internal bool FocusChat() {
        if (ComposerInput is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true }) return ComposerInput.Focus();
        // A reading action can take the transcript out of the tab order once a row holds focus.
        ChatItems.Focusable = true;
        return ChatItems.Focus();
    }

    void ObserveTopics() {
        if (_topics is not null) _topics.Revealing -= OnTopicRevealing;
        _topics = (DataContext as ChatTabViewModel)?.Topics;
        if (_topics is not null) {
            _topics.Revealing += OnTopicRevealing;
            OnTopicRevealing();
        }
    }

    // Posted: the request can come with a switch back to the chat tab, which lays the list out first.
    void OnTopicRevealing() {
        var topics = _topics;
        Dispatcher.UIThread.Post(() => {
            if (ReferenceEquals(topics, _topics) && topics?.TakeReveal() is { } reveal) ShowRow(reveal.Row, reveal.Quote);
        }, DispatcherPriority.Loaded);
    }

    /// Scrolls a row, such as a topic's header, to the top of the transcript, and selects
    /// <paramref name="quote"/> in it, scrolling on to the quote if it falls below the view.
    void ShowRow(ChatItemViewModel target, string? quote = null, bool preserveSelection = false) {
        if (ChatItems.Items is not { } items) return;
        var index = items.IndexOf(target);
        if (index < 0) return;
        if (!preserveSelection && ObservesReading) ReadingNavigation();
        DropToggleAnchor();
        CancelSmoothScroll();
        _thumbFraction = null;
        FollowTail = false;
        EnsureChatScroll();
        if (_scroll is null) return;
        RevealTranscriptRow(index);
        if (ChatItems.ContainerFromIndex(index) is not { } row || row.TranslatePoint(default, _scroll) is not { } top) return;
        var max = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        var clearHeight = Math.Max(1, _scroll.Viewport.Height - _effectiveTopInset - _effectiveBottomInset);
        _scroll.Offset = new Vector(_scroll.Offset.X, Math.Clamp(_scroll.Offset.Y + top.Y - _effectiveTopInset - RevealGap, 0, max));
        if (!preserveSelection)
            foreach (var held in _selectedMarkdown.ToArray()) held.ClearSelection();
        if (quote is null) return;
        foreach (var text in row.GetVisualDescendants().OfType<MarkdownView>()) {
            if (text.Highlight(quote) is not { } found) continue;
            ChatItems.UpdateLayout();
            if (text.TranslatePoint(found.Position, _scroll) is { } at && at.Y + found.Height > _scroll.Viewport.Height - _effectiveBottomInset - RevealGap)
                _scroll.Offset = new Vector(_scroll.Offset.X, Math.Clamp(_scroll.Offset.Y + at.Y - (_effectiveTopInset + clearHeight / 3), 0, max));
            return;
        }
    }

    void RevealTranscriptRow(int index) {
        ChatItems.ScrollIntoView(index);
        ChatItems.UpdateLayout();
    }

    const double RevealGap = 8;

    void ObserveFind() {
        if (_find is not null) _find.Navigated -= OnFindNavigated;
        _currentFindView?.SetCurrentFind(-1);
        _currentFindView = null;
        _find = (DataContext as ChatTabViewModel)?.Find;
        if (_find is not null) _find.Navigated += OnFindNavigated;
    }

    /// A search left open in this chat takes the reader back to its current match, once the
    /// returning session's items are laid out.
    void RestoreFind() {
        if (_find is not { IsOpen: true, Current: not null } find) return;
        Dispatcher.UIThread.Post(() => {
            if (ReferenceEquals(_find, find) && find.Current is { } match) ShowFindMatch(match);
        }, DispatcherPriority.Loaded);
    }

    /// Steps the open search, or opens one when there is none to step.
    public void StepFind(bool backwards) {
        if (_find is not { ActiveQuery: not null } find) {
            OpenFind();
            return;
        }
        if (backwards) find.Previous();
        else find.Next();
    }

    /// Opens the find bar, or takes the reader back to it, with its query selected for retyping.
    public void OpenFind() {
        if (DataContext is not ChatTabViewModel chat) return;
        chat.Find.Open(FirstVisibleIndex());
        FindInput.Focus();
        FindInput.SelectAll();
    }

    void OnFindKeyDown(object? sender, KeyEventArgs e) {
        if (_find is null) return;
        switch (e.Key) {
            case Key.Enter when e.KeyModifiers == KeyModifiers.Shift:
                _find.Previous();
                e.Handled = true;
                break;
            case Key.Enter when e.KeyModifiers == KeyModifiers.None:
                _find.Next();
                e.Handled = true;
                break;
            case Key.Escape when e.KeyModifiers == KeyModifiers.None:
                _find.Close();
                e.Handled = true;
                if (ComposerInput.IsEffectivelyVisible && ComposerInput.IsEffectivelyEnabled) ComposerInput.Focus();
                else ChatItems.Focus();
                break;
        }
    }

    int FirstVisibleIndex() {
        EnsureChatScroll();
        if (_scroll is null) return 0;
        var first = int.MaxValue;
        foreach (var container in ChatItems.GetRealizedContainers()) {
            if (!container.IsVisible || container.TranslatePoint(new Point(0, container.Bounds.Height), _scroll) is not { } bottom) continue;
            if (bottom.Y <= _effectiveTopInset) continue;
            var index = ChatItems.IndexFromContainer(container);
            if (index >= 0) first = Math.Min(first, index);
        }
        return first == int.MaxValue ? 0 : first;
    }

    /// Shown once layout has run: a match the transcript's growth lands on arrives before the list
    /// has realized the new items.
    void OnFindNavigated(ChatFindMatch? match) {
        if (match is null) {
            ShowFindMatch(null);
            return;
        }
        var find = _find;
        Dispatcher.UIThread.Post(() => {
            if (ReferenceEquals(_find, find) && ReferenceEquals(find?.Current, match)) ShowFindMatch(match);
        }, DispatcherPriority.Loaded);
    }

    /// Marks the match current, scrolling it to the middle of the transcript only when any of it is
    /// out of view.
    void ShowFindMatch(ChatFindMatch? match) {
        _currentFindView?.SetCurrentFind(-1);
        _currentFindView = null;
        if (match is null) {
            RefreshSelectionFollowTail();
            return;
        }
        if (ChatItems.Items is null) return;
        var index = match.ItemIndex < ChatItems.Items.Count && ReferenceEquals(ChatItems.Items[match.ItemIndex], match.Item)
            ? match.ItemIndex
            : ChatItems.Items.IndexOf(match.Item);
        if (index < 0) return;
        if (ObservesReading) ReadingNavigation();
        DropToggleAnchor();
        CancelSmoothScroll();
        _thumbFraction = null;
        FollowTail = false;
        EnsureChatScroll();
        if (_scroll is null) return;
        if (Locate(index, match.Ordinal) is { } shown && Within(shown.View, shown.Bounds)) {
            Mark(shown.View, shown.Ordinal);
            return;
        }
        RevealTranscriptRow(index);
        if (Locate(index, match.Ordinal) is not { } target) return;
        Mark(target.View, target.Ordinal);
        if (target.View.TranslatePoint(target.Bounds.Center, _scroll) is not { } center) return;
        var visibleMiddle = _effectiveTopInset + Math.Max(0, _scroll.Viewport.Height - _effectiveTopInset - _effectiveBottomInset) / 2;
        var offset = _scroll.Offset.Y + center.Y - visibleMiddle;
        var max = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        _scroll.Offset = new Vector(_scroll.Offset.X, Math.Clamp(offset, 0, max));
    }

    /// The realized view holding an item's nth match, walking that item's views in order, each
    /// holding as many matches as it highlighted.
    (MarkdownView View, int Ordinal, Rect Bounds)? Locate(int index, int ordinal) {
        if (ChatItems.ContainerFromIndex(index) is not { } container) return null;
        foreach (var view in container.GetSelfAndVisualDescendants().OfType<MarkdownView>()) {
            if (ordinal >= view.FindMatchCount) {
                ordinal -= view.FindMatchCount;
                continue;
            }
            return view.FindMatchBounds(ordinal) is { } bounds ? (view, ordinal, bounds) : null;
        }
        return null;
    }

    bool Within(Visual view, Rect bounds) =>
        _scroll is not null
        && view.TranslatePoint(bounds.TopLeft, _scroll) is { } top
        && view.TranslatePoint(bounds.BottomRight, _scroll) is { } bottom
        && top.Y >= _effectiveTopInset && bottom.Y <= _scroll.Viewport.Height - _effectiveBottomInset;

    void Mark(MarkdownView view, int ordinal) {
        view.SetCurrentFind(ordinal);
        _currentFindView = view;
    }
}
