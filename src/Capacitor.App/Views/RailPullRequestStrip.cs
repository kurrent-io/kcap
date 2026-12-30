using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.PullRequests;

namespace Capacitor.App.Views;

/// A rail row's PRs: a button for each of the first few that fit, and one counting the rest, which opens
/// a list of them all. It lies over the row's own button, which cannot hold others, so the row reserves
/// the room and passes it in rather than this being laid out inside it.
public sealed class RailPullRequestStrip : Panel {
    const int MaxChips = 3;
    const double Spacing = 2;
    const double LeadGap = 2;

    /// The room the classic row's status line leaves, and the simplified row's.
    public static readonly StyledProperty<double> ClassicRoomProperty =
        AvaloniaProperty.Register<RailPullRequestStrip, double>(nameof(ClassicRoom));
    public static readonly StyledProperty<double> SimplifiedRoomProperty =
        AvaloniaProperty.Register<RailPullRequestStrip, double>(nameof(SimplifiedRoom));
    /// Which layout shows. A collapsed layout keeps the bounds it last had, so its room cannot tell.
    public static readonly StyledProperty<bool> SimplifiedProperty =
        AvaloniaProperty.Register<RailPullRequestStrip, bool>(nameof(Simplified));
    /// The simplified row has no status line, so its PRs share the title's.
    public static readonly StyledProperty<bool> InlineProperty =
        AvaloniaProperty.Register<RailPullRequestStrip, bool>(nameof(Inline));
    public static readonly DirectProperty<RailPullRequestStrip, double> MinimumWidthProperty =
        AvaloniaProperty.RegisterDirect<RailPullRequestStrip, double>(nameof(MinimumWidth), o => o.MinimumWidth);

    readonly Chip[] _chips = new Chip[MaxChips];
    readonly Button _more;
    readonly TextBlock _moreText = Number();
    IReadOnlyList<RailPullRequestMenuItem> _items = [];
    /// The chips' own widths and the count's, or null until measured for the current PRs.
    double[]? _widths;
    double _moreWidth;
    RailSessionViewModel? _session;
    /// What to focus once layout settles; a null subject stands for the count.
    (bool Pending, PullRequestSubjectDto? Subject) _focus;

    static RailPullRequestStrip() =>
        AffectsMeasure<RailPullRequestStrip>(ClassicRoomProperty, SimplifiedRoomProperty, SimplifiedProperty, InlineProperty);

    public RailPullRequestStrip() {
        for (var i = 0; i < MaxChips; i++) {
            Children.Add(_chips[i] = new Chip());
            _chips[i].Name = i == 0 ? "SessionPullRequestLink" : null;
        }
        _more = new Button { Name = "SessionMorePullRequests", Content = _moreText, IsVisible = false };
        _more.Classes.Add("railPr");
        _more.Click += OnMoreClick;
        Children.Add(_more);
    }

    public double ClassicRoom {
        get => GetValue(ClassicRoomProperty);
        set => SetValue(ClassicRoomProperty, value);
    }

    public double SimplifiedRoom {
        get => GetValue(SimplifiedRoomProperty);
        set => SetValue(SimplifiedRoomProperty, value);
    }

    public bool Simplified {
        get => GetValue(SimplifiedProperty);
        set => SetValue(SimplifiedProperty, value);
    }

    public bool Inline {
        get => GetValue(InlineProperty);
        set => SetValue(InlineProperty, value);
    }

    /// The least room the PRs need: one of them, and the count when there are more.
    public double MinimumWidth { get; private set => SetAndRaise(MinimumWidthProperty, ref field, value); }

    /// The buttons showing now, in order.
    public IEnumerable<Button> Links => Children.OfType<Button>().Where(b => b.IsVisible);

    /// The session's own button, which this lies beside.
    public Button? Row => this.GetVisualParent()?.GetVisualChildren().OfType<Button>().FirstOrDefault();

    static TextBlock Number() {
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        text.Classes.Add("prNumber");
        return text;
    }

    /// Made once and reused, so a refresh keeps focus and an open tooltip.
    sealed class Chip : Button {
        readonly PullRequestStatusLabel _state = new() { ShowText = false, DataContext = null, VerticalAlignment = VerticalAlignment.Center };
        readonly TextBlock _number = Number();

        protected override Type StyleKeyOverride => typeof(Button);

        public Chip() {
            Classes.Add("railPr");
            IsVisible = false;
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { _state, _number } };
        }

        public RailPullRequestMenuItem? Item { get; private set; }

        public void Show(RailPullRequestMenuItem item, RailSessionViewModel session, string text) {
            Item = item;
            _state.DataContext = item.Status;
            _number.Text = text;
            Command = session.OpenPullRequestChoiceCommand;
            CommandParameter = item;
            AutomationProperties.SetName(this, session.PullRequestChipName(item));
            StructuredTooltip.SetModel(this, session.PullRequestTip(item));
        }

        public void Clear() {
            Item = null;
            IsVisible = false;
            StructuredTooltip.SetModel(this, null);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        Follow(DataContext as RailSessionViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        Follow(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e) {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree()) Follow(DataContext as RailSessionViewModel);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
        base.OnPropertyChanged(change);
        if (change.Property == SimplifiedProperty) Refresh();
    }

    void Follow(RailSessionViewModel? session) {
        if (ReferenceEquals(_session, session)) return;
        if (_session is not null) _session.PropertyChanged -= OnSessionChanged;
        _session = session;
        if (session is null) return;
        session.PropertyChanged += OnSessionChanged;
        Refresh();
    }

    // The PRs are announced before the row hides this for having none, while the focused chip can still
    // be told. The name also changes with the session's title, which every chip's name and tip carries.
    void OnSessionChanged(object? sender, PropertyChangedEventArgs e) {
        if (e.PropertyName is nameof(RailSessionViewModel.PullRequest) or nameof(RailSessionViewModel.AllPullRequestsName)) Refresh();
    }

    void Refresh() {
        if (_session is not { } session) return;
        KeepFocus();
        _items = session.PullRequest?.MenuItems ?? [];
        for (var i = 0; i < MaxChips; i++) {
            if (i < _items.Count)
                _chips[i].Show(_items[i], session, !Simplified && _items.Count == 1 ? $"PR {_items[i].NumberLabel}" : _items[i].NumberLabel);
            else _chips[i].Clear();
        }
        if (_items.Count > 1) {
            AutomationProperties.SetName(_more, session.AllPullRequestsName);
            StructuredTooltip.SetModel(_more, session.AllPullRequestsTip);
        } else {
            _more.IsVisible = false;
            StructuredTooltip.SetModel(_more, null);
        }
        if (_items.Count == 0) MinimumWidth = 0;
        _widths = null;
        InvalidateMeasure();
    }

    // The focused button can come to show another PR, or none: focus follows the PR it was on, and
    // goes to the row once that PR has no button.
    void KeepFocus() {
        if (_focus.Pending) return;
        if (_chips.FirstOrDefault(c => c.IsFocused) is { } chip) _focus = (true, chip.Item?.Subject);
        else if (_more.IsFocused) _focus = (true, null);
        else return;
        Dispatcher.UIThread.Post(() => {
            var subject = _focus.Subject;
            _focus = default;
            if (!this.IsAttachedToVisualTree()) return;
            var target = !IsEffectivelyVisible ? null
                : subject is null ? (_more.IsVisible ? _more : null)
                : _chips.FirstOrDefault(c => c.IsVisible && c.Item?.Subject == subject);
            target ??= Row;
            if (target is { IsFocused: false }) target.Focus(InputModality.Method(NavigationMethod.Directional));
        }, DispatcherPriority.Loaded);
    }

    protected override Size MeasureOverride(Size availableSize) {
        if (_items.Count == 0) return default;
        // A visible button that measures differently means the text size or theme changed under them all.
        if (_widths is null || _chips.Where((c, i) => c.IsVisible && Natural(c).Width != _widths[i]).Any()) MeasureAll();
        var count = Simplified && Inline ? 1
            : RailPullRequestFit.Count(_widths!, _moreWidth, Spacing, (Simplified ? SimplifiedRoom : ClassicRoom) - LeadGap, _items.Count);
        if (_chips.Skip(count).Any(c => c.IsFocused) || _more.IsFocused && count == _items.Count) KeepFocus();
        for (var i = 0; i < MaxChips; i++) _chips[i].IsVisible = i < count;
        _more.IsVisible = count < _items.Count;
        if (_more.IsVisible) ShowMore(_items.Count - count);
        MinimumWidth = LeadGap + _widths![0] + (_items.Count > 1 ? Spacing + _moreWidth : 0);

        double width = 0, height = 0;
        foreach (var link in Links) {
            var size = Natural(link);
            width += size.Width + (width > 0 ? Spacing : 0);
            height = Math.Max(height, size.Height);
        }
        return new(width, height);
    }

    // Changing a child's visibility while its panel is measuring does not invalidate the panel again.
    void MeasureAll() {
        var chips = _chips.Take(Math.Min(MaxChips, _items.Count)).ToArray();
        foreach (var chip in chips) {
            chip.IsVisible = true;
            InvalidateWithin(chip);
        }
        _widths = [.. chips.Select(c => Natural(c).Width)];
        if (_items.Count == 1) return;
        _more.IsVisible = true;
        ShowMore(_items.Count - 1);
        _moreWidth = Natural(_more).Width;
    }

    void ShowMore(int hidden) {
        var text = "+" + hidden.ToString(CultureInfo.InvariantCulture);
        if (_moreText.Text == text) return;
        _moreText.Text = text;
        InvalidateWithin(_more);
    }

    // New text invalidates only its own text block; the button around it would answer with its last size.
    static void InvalidateWithin(Button button) {
        foreach (var part in button.GetSelfAndVisualDescendants().OfType<Layoutable>()) part.InvalidateMeasure();
    }

    static Size Natural(Layoutable child) {
        child.Measure(Size.Infinity);
        return child.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize) {
        var x = 0.0;
        foreach (var link in Links) {
            link.Arrange(new Rect(x, 0, link.DesiredSize.Width, finalSize.Height));
            x += link.DesiredSize.Width + Spacing;
        }
        return finalSize;
    }

    void OnMoreClick(object? sender, RoutedEventArgs e) {
        if (_session is not { PullRequest: { } summary } session) return;
        var rows = new StackPanel { Spacing = 2, Margin = new Thickness(6) };
        var flyout = new Flyout {
            Placement = PlacementMode.BottomEdgeAlignedRight, VerticalOffset = 6,
            Content = new ScrollViewer { Content = rows, MaxHeight = 400, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
        };
        flyout.FlyoutPresenterClasses.Add("kcapPanel");
        flyout.FlyoutPresenterClasses.Add("sidePaneFlyout");
        foreach (var item in summary.MenuItems) rows.Children.Add(Option(session, item, flyout));
        // Close when the access-aware summary changes, including expiry or removal.
        PropertyChangedEventHandler changed = (_, args) => {
            if (args.PropertyName == nameof(RailSessionViewModel.PullRequest)) flyout.Hide();
        };
        session.PropertyChanged += changed;
        flyout.Closed += (_, _) => session.PropertyChanged -= changed;
        flyout.Opened += (_, _) => rows.Children.OfType<Button>().FirstOrDefault()?.Focus();
        FlyoutBase.SetAttachedFlyout(_more, flyout);
        flyout.ShowAt(_more);
        e.Handled = true;
    }

    Button Option(RailSessionViewModel session, RailPullRequestMenuItem item, Flyout flyout) {
        var state = new PullRequestStatusLabel {
            DataContext = item.Status, ShowText = false, IsHitTestVisible = false,
            Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
        };
        var detail = new TextBlock {
            Text = item.Detail, FontSize = TypeScale.Small, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = (IBrush)this.FindResource("KcapMutedBrush")!, VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(detail, 1);
        var option = new Button {
            Content = new StackPanel {
                Spacing = 3,
                Children = {
                    new TextBlock {
                        Text = item.Label, FontSize = TypeScale.Body, TextTrimming = TextTrimming.CharacterEllipsis,
                        Foreground = (IBrush)this.FindResource("KcapTextBrush")!,
                    },
                    new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { state, detail } },
                },
            },
            DataContext = item, MinWidth = 240, MaxWidth = 360, Padding = new Thickness(10, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        option.Classes.Add("kcapGhost");
        AutomationProperties.SetName(option, $"Open {item.Detail}: {item.Label}");
        StructuredTooltip.SetModel(option, item.PickerTip);
        option.Click += (_, _) => {
            flyout.Hide();
            session.OpenPullRequestChoiceCommand.Execute(item).Subscribe();
        };
        return option;
    }
}
