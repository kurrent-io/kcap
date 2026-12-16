using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Platform;
using Avalonia.Threading;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using ReactiveUI.Reactive;

namespace Capacitor.App.Views;

public partial class SettingsWindow : Window {
    /// Classic's drag strip. Modern's islands start lower, and the strip grows to that band.
    internal const double UnscaledChromeHeight = 40;
    const double ModernChromeHeight = 52;

    IDisposable? _contentScaleSubscription;
    double _scale = UiScale.Default;
    // The screen PlaceOver chose. Until the window is shown, it is on no screen the platform can name.
    Screen? _placedOn;

    readonly TextBlock? _windowTitle;
    double _compactProgress;

    public SettingsWindow() {
        InitializeComponent();
        _windowTitle = WindowChrome.UseTitle(this);
        // Coming back from System Settings is an activation, and the only signal that access changed.
        Activated += (_, _) => (DataContext as SettingsViewModel)?.RefreshNotificationAccess();
        // A move, a display scaling change and a resized work area each change what the screen offers.
        PositionChanged += (_, _) => RefreshSize();
        ScalingChanged += (_, _) => RefreshSize();
        Screens? watchedScreens = null;
        void OnScreensChanged(object? sender, EventArgs e) => RefreshSize();
        Opened += (_, _) => {
            if (watchedScreens is not null || Screens is not { } screens) return;
            watchedScreens = screens;
            screens.Changed += OnScreensChanged;
        };
        SettingsTabs.TemplateApplied += (_, e) => {
            _compactHeader = e.NameScope.Find<Border>("PART_CompactHeader");
            _compactHeaderBlur = e.NameScope.Find<BackdropBlur>("PART_CompactHeaderBlur");
            _compactTitle = e.NameScope.Find<TextBlock>("PART_CompactTitle");
            ShowCompactTitle(0, null);
        };
        Classes.CollectionChanged += (_, _) => ApplyChromeHeight();
        AddHandler(ScrollViewer.ScrollChangedEvent, OnPageScrolled, RoutingStrategies.Bubble);
        SettingsTabs.SelectionChanged += (_, _) => {
            _pageScroll = null;
            Dispatcher.UIThread.Post(SyncCompactTitle, DispatcherPriority.Loaded);
        };
        Closed += (_, _) => {
            _contentScaleSubscription?.Dispose();
            if (watchedScreens is not null) watchedScreens.Changed -= OnScreensChanged;
        };
    }

    /// The text size the main window uses, followed live so the Appearance page previews its own change.
    public UiScaleSetting? ContentScale {
        get;
        set {
            field = value;
            _contentScaleSubscription?.Dispose();
            _contentScaleSubscription = value?.Changes
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(ApplyScale);
        }
    }

    void ApplyScale(double scale) {
        _scale = scale;
        ScaleHost.LayoutTransform = scale == UiScale.Default ? null : new ScaleTransform(scale, scale);
        ApplyChromeHeight();
        RefreshSize();
    }

    void ApplyChromeHeight() {
        ChromeStrip.Height = (Classes.Contains(global::Capacitor.App.DesktopModernChrome.ModernClass) ? ModernChromeHeight : UnscaledChromeHeight) * _scale;
        ApplyTitleOpacity();
    }

    // Classic's compact page title occupies this band once the page scrolls; Modern's band stays empty.
    void ApplyTitleOpacity() {
        if (_windowTitle is null) return;
        _windowTitle.Opacity = Classes.Contains(global::Capacitor.App.DesktopModernChrome.ModernClass) ? 1 : 1 - _compactProgress;
    }

    /// Call before Show(): opens centred over <paramref name="owner"/>, on the screen it is on and
    /// sized for that screen. Without a visible owner the window keeps its default placement.
    public void PlaceOver(Window? owner) {
        if (owner is not { IsVisible: true } || owner.WindowState == WindowState.Minimized
            || owner.Screens?.ScreenFromWindow(owner) is not { } screen) return;
        _placedOn = screen;
        _scale = ContentScale?.Current ?? _scale;
        ApplySize(screen);
        var frame = owner.FrameSize ?? owner.ClientSize;
        var ownerFrame = new PixelRect(owner.Position, PixelSize.FromSize(frame, owner.DesktopScaling));
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = SettingsPlacement.CentreOver(ownerFrame, new Size(Width, Height),
            new ScreenArea(screen.Bounds, screen.WorkingArea, screen.Scaling));
    }

    // A closed window has no platform window to ask a screen about.
    void RefreshSize() {
        if (PlatformImpl is null) return;
        var screen = (IsVisible ? Screens?.ScreenFromWindow(this) : null) ?? _placedOn ?? Screens?.Primary;
        var before = new Size(Width, Height);
        ApplySize(screen);
        // Only a size change moves the window: correcting every move would fight a drag across monitors.
        if (!IsVisible || screen is null || new Size(Width, Height) == before) return;
        var inside = SettingsPlacement.Inside(Position, new Size(Width, Height),
            new ScreenArea(screen.Bounds, screen.WorkingArea, screen.Scaling));
        if (inside != Position) Position = inside;
    }

    // The window cannot be resized, so it grows with the text size itself, bounded by its screen.
    void ApplySize(Screen? screen) {
        var available = screen is null ? (Size?)null : screen.WorkingArea.Size.ToSize(screen.Scaling);
        var size = SettingsPlacement.Size(_scale, available);
        Width = size.Width;
        Height = size.Height;
    }

    // Scrolled this far, the large title has gone under the strip and only the compact one is left.
    const double TitleHandoff = 80;
    Border? _compactHeader;
    BackdropBlur? _compactHeaderBlur;
    TextBlock? _compactTitle;
    ScrollViewer? _pageScroll;

    void OnPageScrolled(object? sender, ScrollChangedEventArgs e) {
        if (e.Source is ScrollViewer page && ReferenceEquals(page, _pageScroll ??= SelectedPageScroll())) ShowCompactTitle(page);
    }

    ScrollViewer? SelectedPageScroll() =>
        (SettingsTabs.SelectedContent as Visual)?.GetSelfAndVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    void SyncCompactTitle() {
        _pageScroll = SelectedPageScroll();
        if (_pageScroll is null) ShowCompactTitle(0, null);
        else ShowCompactTitle(_pageScroll);
    }

    void ShowCompactTitle(ScrollViewer page) {
        var title = page.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Classes.Contains("kcapTitle"));
        var linear = Math.Clamp((page.Offset.Y - 8) / TitleHandoff, 0, 1);
        // Smoothstep: the handoff eases in and out instead of starting and stopping at full speed.
        var progress = linear * linear * (3 - 2 * linear);
        if (title is not null) title.Opacity = 1 - progress;
        ShowCompactTitle(progress, title?.Text);
    }

    void ShowCompactTitle(double progress, string? text) {
        _compactProgress = progress;
        ApplyTitleOpacity();
        if (_compactTitle is null || _compactHeader is null) return;
        _compactTitle.Text = text;
        _compactTitle.Opacity = progress;
        _compactTitle.RenderTransform = TransformOperations.Parse(FormattableString.Invariant($"translateY({(1 - progress) * 8}px)"));
        _compactHeaderBlur?.SetCurrentValue(OpacityProperty, progress);
        _compactHeader.BorderBrush = progress > 0 ? (IBrush?)this.FindResource("KcapBorderBrush") : Brushes.Transparent;
    }

    void OnChromePointerPressed(object? sender, PointerPressedEventArgs e) => WindowChrome.BeginDrag(this, e);

    void OnProfileCardClick(object? sender, RoutedEventArgs e) {
        if ((DataContext as SettingsViewModel)?.Profiles is not null) SettingsTabs.SelectedItem = ProfilesTab;
    }

    async void OnCopyVersionInfo(object? sender, RoutedEventArgs e) {
        if ((DataContext as SettingsViewModel)?.About is not { } about || Clipboard is not { } clipboard) return;
        try {
            await clipboard.SetTextAsync(about.VersionReport);
            AboutCopyText.Text = "Copied";
            AboutCopyIcon.Kind = Lucide.Avalonia.LucideIconKind.Check;
        } catch (Exception) {
            AboutCopyText.Text = "Copy failed";
        }
        DispatcherTimer.RunOnce(() => {
            AboutCopyText.Text = "Copy version info";
            AboutCopyIcon.Kind = Lucide.Avalonia.LucideIconKind.Copy;
        }, TimeSpan.FromSeconds(1.5));
    }

    public void ShowSearch() => SettingsTabs.SelectedItem = SearchTab;

    public void ShowPage(SettingsTab page) {
        if (page == SettingsTab.Search) ShowSearch();
        else if (page == SettingsTab.Harnesses) SettingsTabs.SelectedItem = HarnessesTab;
        else if (page == SettingsTab.About) SettingsTabs.SelectedItem = AboutTab;
    }
}
