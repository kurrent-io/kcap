using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.ViewModels.Onboarding;

namespace Capacitor.App.Views.Onboarding;

/// The onboarding flow as a pane of the main window. DataContext is the OnboardingViewModel.
public partial class OnboardingPaneView : UserControl {
    static readonly TimeSpan StepTransitionDuration = TimeSpan.FromMilliseconds(220);

    readonly TranslateTransform _headerSlide = new();
    readonly TranslateTransform _contentSlide = new();

    OnboardingViewModel? _observed;
    int _lastStepIndex = -1;
    int _transitionDirection = 1;
    TimeSpan? _transitionStart;
    bool _transitioning;

    public OnboardingPaneView() {
        InitializeComponent();
        DataContextChanged += (_, _) => {
            if (this.IsAttachedToVisualTree()) Observe(DataContext as OnboardingViewModel);
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        Observe(DataContext as OnboardingViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        ResetStepTransition();
        Observe(null);
        base.OnDetachedFromVisualTree(e);
    }

    void Observe(OnboardingViewModel? vm) {
        if (_observed is not null) _observed.PropertyChanged -= OnStepChanged;
        _observed = vm;
        _lastStepIndex = IndexOf(vm);
        if (_observed is not null) _observed.PropertyChanged += OnStepChanged;
    }

    static int IndexOf(OnboardingViewModel? vm) {
        if (vm is null) return -1;
        for (var i = 0; i < vm.Steps.Count; i++) {
            if (ReferenceEquals(vm.Steps[i], vm.Current)) return i;
        }
        return -1;
    }

    void OnStepChanged(object? sender, PropertyChangedEventArgs e) {
        if (e.PropertyName != nameof(OnboardingViewModel.Current)) return;
        StepScroll.Offset = default;
        TitleBarRule.Opacity = 0;
        TitleBarBlur.Opacity = 0;
        WindowTitleText.Opacity = 1;
        CompactStepTitle.Opacity = 0;
        StepTitleText.Opacity = 1;

        var nextIndex = IndexOf(_observed);
        var direction = _lastStepIndex >= 0 && nextIndex >= 0 && nextIndex < _lastStepIndex ? -1 : 1;
        _lastStepIndex = nextIndex;
        StartStepTransition(direction);
    }

    void StartStepTransition(int direction) {
        if (ReducedMotion.IsOn
            || TopLevel.GetTopLevel(this) is not { } top
            || top.Classes.Contains(DesktopModernChrome.ReduceMotionClass)) {
            ResetStepTransition();
            return;
        }

        _transitionDirection = direction;
        _transitionStart = null;
        StepHeaderCopy.Opacity = 0;
        StepContent.Opacity = 0;
        _headerSlide.X = direction * 14.0;
        _contentSlide.X = direction * 22.0;
        StepHeaderCopy.RenderTransform = _headerSlide;
        StepContent.RenderTransform = _contentSlide;

        if (!_transitioning) {
            _transitioning = true;
            top.RequestAnimationFrame(OnStepTransitionFrame);
        }
    }

    void OnStepTransitionFrame(TimeSpan frameTime) {
        if (!_transitioning) return;
        if (ReducedMotion.IsOn
            || TopLevel.GetTopLevel(this) is not { } top
            || top.Classes.Contains(DesktopModernChrome.ReduceMotionClass)) {
            ResetStepTransition();
            return;
        }

        _transitionStart ??= frameTime;
        var elapsed = Math.Max(0.0, (frameTime - _transitionStart.Value).TotalSeconds);
        var t = Math.Clamp(elapsed / StepTransitionDuration.TotalSeconds, 0.0, 1.0);
        var eased = 1.0 - Math.Pow(1.0 - t, 3.0);

        StepHeaderCopy.Opacity = 0.15 + 0.85 * eased;
        StepContent.Opacity = eased;
        _headerSlide.X = _transitionDirection * 14.0 * (1.0 - eased);
        _contentSlide.X = _transitionDirection * 22.0 * (1.0 - eased);

        if (t < 1.0) top.RequestAnimationFrame(OnStepTransitionFrame);
        else ResetStepTransition();
    }

    void ResetStepTransition() {
        _transitioning = false;
        _transitionStart = null;
        StepHeaderCopy.ClearValue(OpacityProperty);
        StepHeaderCopy.ClearValue(RenderTransformProperty);
        StepContent.ClearValue(OpacityProperty);
        StepContent.ClearValue(RenderTransformProperty);
    }

    void OnStepScrolled(object? sender, ScrollChangedEventArgs e) {
        var scrolled = StepScroll.Offset.Y > 0;
        TitleBarRule.Opacity = scrolled ? 1 : 0;
        TitleBarBlur.Opacity = Math.Clamp(StepScroll.Offset.Y / 24.0, 0, 1);
        if (StepTitleText.Bounds.Height <= 0 || StepTitleText.TranslatePoint(default, StepScroll) is not { } position) return;
        var linear = Math.Clamp(-position.Y / StepTitleText.Bounds.Height, 0, 1);
        var progress = linear * linear * (3 - 2 * linear);
        StepTitleText.Opacity = 1 - progress;
        WindowTitleText.Opacity = 1 - progress;
        CompactStepTitle.Opacity = progress;
        CompactStepTitle.RenderTransform = new TranslateTransform(0, (1 - progress) * 8);
    }

    void OnChromePointerPressed(object? sender, PointerPressedEventArgs e) => WindowChrome.BeginDrag(this, e);
}
