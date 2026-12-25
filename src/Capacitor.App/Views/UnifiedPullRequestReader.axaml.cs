using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;
using MarkView.Avalonia;

namespace Capacitor.App.Views;

public sealed partial class UnifiedPullRequestReader : UserControl {
    readonly (string Key, Control Region, Control Heading)[] _sections;
    readonly UnifiedPullRequestGroupView[] _groups;
    UnifiedPullRequestPage? _page;
    bool _layoutQueued;
    bool _restore;
    bool _positioning;
    bool _suppressFocusScroll;
    double _headerOverlap;
    ScrollBar? _verticalScrollBar;

    /// How much of the page's top the session header covers in Modern glass. The page starts below
    /// it at rest, scrolls beneath its blur, and treats its lower edge as the top of the reading area.
    internal double HeaderOverlap {
        get => _headerOverlap;
        set {
            value = Math.Max(0, value);
            if (_headerOverlap.Equals(value)) return;
            _headerOverlap = value;
            ApplyHeaderOverlap();
        }
    }

    void ApplyHeaderOverlap() {
        PageContent.Margin = new Thickness(24, 20 + _headerOverlap, 24, 28);
        _verticalScrollBar ??= PageScroll.GetVisualDescendants().OfType<ScrollBar>()
            .FirstOrDefault(bar => bar.Orientation == Avalonia.Layout.Orientation.Vertical && ReferenceEquals(bar.TemplatedParent, PageScroll));
        _verticalScrollBar?.Margin = new Thickness(0, _headerOverlap > 0 ? _headerOverlap + 4 : 0, 0, 0);
    }

    public UnifiedPullRequestReader() {
        InitializeComponent();
        _groups = [Checks, Reviewers, SubmittedReviews, FileThreads, GeneralComments];
        _sections = [
            ("overview", Overview, OverviewHeading),
            ("description", DescriptionSection, DescriptionHeading),
            ("checks", Checks, Checks.Heading),
            ("reviewers", Reviewers, Reviewers.Heading),
            ("reviews", SubmittedReviews, SubmittedReviews.Heading),
            ("threads", FileThreads, FileThreads.Heading),
            ("conversation", GeneralComments, GeneralComments.Heading),
            ("conflicts", Conflicts, ConflictsHeading),
        ];
        DataContextChanged += (_, _) => SetPage(DataContext as UnifiedPullRequestPage);
        PageScroll.TemplateApplied += (_, _) => {
            _verticalScrollBar = null;
            Dispatcher.UIThread.Post(ApplyHeaderOverlap, DispatcherPriority.Loaded);
        };
        PageScroll.ScrollChanged += (_, e) => {
            if (_positioning || !CanTrack) return;
            if (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0) QueueLayout(restore: true);
            else if (e.OffsetDelta.Y != 0 && !_restore) {
                RecordAnchor();
                QueueLayout();
            }
        };
        PageScroll.AddHandler(GotFocusEvent, OnScrollGotFocus);
        PageScroll.AddHandler(RequestBringIntoViewEvent, OnRequestBringIntoView, RoutingStrategies.Bubble, handledEventsToo: true);
        PageContent.AddHandler(PointerPressedEvent, OnContentPress, RoutingStrategies.Tunnel, handledEventsToo: true);
        PageContent.AddHandler(KeyDownEvent, OnContentKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    bool CanTrack => _page is { ShowContent: true } && this.IsAttachedToVisualTree() && IsEffectivelyVisible;

    void SetPage(UnifiedPullRequestPage? page) {
        if (_page is { } old) {
            old.RestoreAnchor -= RestoreAnchor;
            old.CanReadChanged -= OnCanReadChanged;
            old.JumpRequested -= OnJumpRequested;
        }
        _page = page;
        if (page is null) return;
        page.RestoreAnchor += RestoreAnchor;
        page.CanReadChanged += OnCanReadChanged;
        page.JumpRequested += OnJumpRequested;
        RestoreAnchor();
    }

    void OnCanReadChanged() => QueueLayout();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        RestoreAnchor();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && change.GetNewValue<bool>()) RestoreAnchor();
    }

    /// Puts focus back in the page without moving it: the restored reading position wins over
    /// bringing the focused heading into view. Keyboard focus elsewhere still scrolls as usual.
    internal void FocusReader() {
        _suppressFocusScroll = true;
        var method = InputModality.Method();
        try {
            if (_page is { ShowContent: true } page) {
                var heading = _sections.FirstOrDefault(item => item.Key == page.Anchor.Section).Heading;
                if (heading is { IsEffectivelyVisible: true } && heading.Focus(method)) return;
            }
            if (!OverviewHeading.IsEffectivelyVisible || !OverviewHeading.Focus(method))
                PageScroll.Focus(method);
        } finally {
            _suppressFocusScroll = false;
        }
    }

    void OnJump(object? sender, RoutedEventArgs e) {
        if (sender is Button { Tag: string destination }) _page?.Jump(destination);
    }

    void OnJumpRequested(string destination) {
        RestoreAnchor();
        if (CanTrack) FocusDestination(destination);
    }

    void FocusDestination(string destination) {
        _suppressFocusScroll = true;
        try {
            var section = _sections.FirstOrDefault(item => item.Key == destination);
            if (section.Heading is { IsEffectivelyVisible: true } heading && heading.Focus(InputModality.Method()))
                _page?.AcknowledgeJumpFocus();
        } finally {
            _suppressFocusScroll = false;
        }
    }

    void OnContentPress(object? sender, PointerPressedEventArgs e) {
        if (!IsJumpControl(e.Source) && CanTrack && !_positioning && !_restore) RecordAnchor();
    }

    void OnContentKeyDown(object? sender, KeyEventArgs e) {
        if (e.Key is Key.Enter or Key.Space && !IsJumpControl(e.Source) && CanTrack && !_positioning && !_restore)
            RecordAnchor();
    }

    static bool IsJumpControl(object? source) =>
        (source as Visual)?.GetSelfAndVisualAncestors().OfType<Button>().Any(button => button.Classes.Contains("readerJump")) == true;

    void OnScrollGotFocus(object? sender, FocusChangedEventArgs e) {
        if (_suppressFocusScroll || _positioning || !CanTrack) return;
        if (e.NavigationMethod is not (NavigationMethod.Tab or NavigationMethod.Directional)) return;
        if (e.Source is not Control control || control is MarkdownViewer || ReferenceEquals(control, PageScroll)) return;
        ScrollIntoClearBand(control, new Rect(control.Bounds.Size));
    }

    void OnRequestBringIntoView(object? sender, RequestBringIntoViewEventArgs e) {
        if (_suppressFocusScroll || _positioning || !CanTrack || e.TargetObject is not { } target) return;
        _positioning = true;
        try {
            PageScroll.UpdateLayout();
        } finally {
            _positioning = false;
        }
        if (_headerOverlap > 0 && ScrollIntoClearBand(target, e.TargetRect)) return;
        RecordAnchor();
        QueueLayout();
    }

    bool ScrollIntoClearBand(Visual target, Rect rect) {
        if (target.TranslatePoint(rect.Position, PageScroll) is not { } point) return false;
        var clearTop = _headerOverlap + 8;
        var clearBottom = Math.Max(clearTop + 24, PageScroll.Viewport.Height - 8);
        if (point.Y >= clearTop && point.Y + rect.Height <= clearBottom) return false;
        if (point.Y <= clearTop && point.Y + rect.Height >= clearBottom) return false;
        var delta = point.Y < clearTop
            ? point.Y - clearTop
            : point.Y + rect.Height - clearBottom;
        var maxOffset = Math.Max(0, PageScroll.Extent.Height - PageScroll.Viewport.Height);
        var next = Math.Clamp(PageScroll.Offset.Y + delta, 0, maxOffset);
        if (Math.Abs(next - PageScroll.Offset.Y) < 0.5) return false;
        _positioning = true;
        try {
            PageScroll.Offset = new Vector(PageScroll.Offset.X, next);
            PageScroll.UpdateLayout();
        } finally {
            _positioning = false;
        }
        RecordAnchor();
        QueueLayout();
        return true;
    }

    void RestoreAnchor() => QueueLayout(restore: true);

    void QueueLayout(bool restore = false) {
        _restore |= restore;
        if (_layoutQueued) return;
        _layoutQueued = true;
        Dispatcher.UIThread.Post(() => {
            _layoutQueued = false;
            if (!CanTrack || _page is not { } page) return;
            if (page.PendingJumpFocus is { } destination) {
                PageScroll.UpdateLayout();
                FocusDestination(destination);
                // A section that is not on the page now must not take focus when it appears later.
                page.AcknowledgeJumpFocus();
            }
            if (_restore) PositionAt(page.Anchor);
            _restore = false;
            RevealVisibleGroups();
        }, DispatcherPriority.Loaded);
    }

    void PositionAt(UnifiedPullRequestPage.ReadingAnchor anchor) {
        _positioning = true;
        try {
            PageScroll.UpdateLayout();
            var target = _sections.FirstOrDefault(section => section.Key == anchor.Section).Region;
            if (target is not { IsEffectivelyVisible: true }) target = Overview;
            var row = (target as UnifiedPullRequestGroupView)?.FindRow(anchor.Row);
            var offset = (row ?? target).TranslatePoint(default, PageScroll)?.Y ?? 0;
            PageScroll.Offset = new Vector(0, anchor is { Section: "overview", Row: null, Offset: 0 }
                ? 0 : Math.Max(0, PageScroll.Offset.Y + offset - _headerOverlap + (anchor.Row is null || row is not null ? anchor.Offset : 0)));
            PageScroll.UpdateLayout();
        } finally {
            _positioning = false;
        }
    }

    void RecordAnchor() {
        if (_page is not { } page) return;
        if (PageScroll.Offset.Y <= 0) {
            page.Anchor = new("overview", null, 0);
            return;
        }
        var top = _sections[0];
        foreach (var section in _sections) {
            if (!section.Region.IsEffectivelyVisible || section.Region.TranslatePoint(default, PageScroll) is not { } point || point.Y > _headerOverlap) continue;
            top = section;
        }
        var row = (top.Region as UnifiedPullRequestGroupView)?.RowAtTop(PageScroll, _headerOverlap);
        var y = (row ?? top.Region).TranslatePoint(default, PageScroll)?.Y ?? 0;
        page.Anchor = new(top.Key, UnifiedPullRequestGroupView.RowKey(row), _headerOverlap - y);
    }

    void RevealVisibleGroups() {
        if (PageScroll.Viewport.Height <= _headerOverlap) return;
        foreach (var group in _groups) {
            if (!group.IsEffectivelyVisible || group.TranslatePoint(default, PageScroll) is not { } point) continue;
            var height = Math.Max(group.Bounds.Height, group.Heading.Bounds.Height);
            if (point.Y + height > _headerOverlap && point.Y < PageScroll.Viewport.Height)
                (group.DataContext as UnifiedPullRequestGroup)?.RevealIfUnloaded();
        }
    }
}
