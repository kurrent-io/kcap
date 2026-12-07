using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace Capacitor.App.Views;

internal sealed class KeyboardFocusHalo : Control {
    public static readonly AttachedProperty<bool> TrackProperty =
        AvaloniaProperty.RegisterAttached<KeyboardFocusHalo, Control, bool>("Track");

    public static readonly AttachedProperty<bool> ShowProperty =
        AvaloniaProperty.RegisterAttached<KeyboardFocusHalo, Control, bool>("Show");

    const double Stroke = 2;
    const double Gap = 1;

    readonly Control _target;
    Rect? _viewport;
    Control? _face;

    static KeyboardFocusHalo() {
        TrackProperty.Changed.AddClassHandler<Control>(OnTrackChanged);
        PointerPressedEvent.AddClassHandler<TopLevel>(OnPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        ShowProperty.Changed.AddClassHandler<Control>((control, _) => {
            if (GetShow(control)) AdornerLayer.SetAdorner(control, new KeyboardFocusHalo(control));
            else if (AdornerLayer.GetAdorner(control) is KeyboardFocusHalo) AdornerLayer.SetAdorner(control, null);
        });
    }

    KeyboardFocusHalo(Control target) {
        _target = target;
        IsHitTestVisible = false;
        AdornerLayer.SetIsClipEnabled(this, false);
    }

    public static bool GetTrack(Control control) => control.GetValue(TrackProperty);
    public static void SetTrack(Control control, bool value) => control.SetValue(TrackProperty, value);
    public static bool GetShow(Control control) => control.GetValue(ShowProperty);
    public static void SetShow(Control control, bool value) => control.SetValue(ShowProperty, value);

    public static void FocusFromKeyboard(Control control) {
        if (!control.Focus(NavigationMethod.Tab)) return;
        // A shortcut can return to a field that already has pointer focus.
        if (!GetTrack(control)) {
            SetTrack(control, true);
            control.LostFocus += ClearShortcutFocus;
        }
        ((IPseudoClasses)control.Classes).Set(":keyboard-focus", true);
    }

    static void ClearShortcutFocus(object? sender, FocusChangedEventArgs e) {
        if (sender is not Control control || e.Source != control) return;
        control.LostFocus -= ClearShortcutFocus;
        control.ClearValue(TrackProperty);
    }

    static void OnTrackChanged(Control control, AvaloniaPropertyChangedEventArgs _) {
        if (GetTrack(control)) {
            ((IPseudoClasses)control.Classes).Set(":keyboard-focus", true);
            control.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        } else {
            control.RemoveHandler(KeyDownEvent, OnKeyDown);
            ((IPseudoClasses)control.Classes).Set(":keyboard-focus", false);
        }
    }

    // Avalonia retains :focus-visible when the pointer takes over on the already focused control.
    static void OnPointerPressed(TopLevel root, PointerPressedEventArgs _) {
        if (root.FocusManager?.GetFocusedElement() is Control control && GetTrack(control))
            ((IPseudoClasses)control.Classes).Set(":keyboard-focus", false);
    }

    static void OnKeyDown(object? sender, KeyEventArgs _) =>
        ((IPseudoClasses)((Control)sender!).Classes).Set(":keyboard-focus", true);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        _target.EffectiveViewportChanged += OnViewportChanged;
        _target.LayoutUpdated += OnLayoutUpdated;
        if (_target is TemplatedControl templated) {
            templated.TemplateApplied += OnTemplateApplied;
            _face = FindFace(templated);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        _target.EffectiveViewportChanged -= OnViewportChanged;
        _target.LayoutUpdated -= OnLayoutUpdated;
        if (_target is TemplatedControl templated) templated.TemplateApplied -= OnTemplateApplied;
        _face = null;
        _viewport = null;
        base.OnDetachedFromVisualTree(e);
    }

    void OnViewportChanged(object? sender, EffectiveViewportChangedEventArgs e) {
        _viewport = e.EffectiveViewport;
        InvalidateVisual();
    }

    void OnLayoutUpdated(object? sender, EventArgs e) => InvalidateVisual();

    void OnTemplateApplied(object? sender, TemplateAppliedEventArgs e) {
        _face = FindFace((TemplatedControl)_target);
        InvalidateVisual();
    }

    static Control? FindFace(TemplatedControl target) =>
        target.GetTemplateDescendants().OfType<Control>().FirstOrDefault(c =>
            c is Border { Name: "PART_BorderElement" or "Background" or "SwitchTrack" or "FocusBorder" }
                or ContentPresenter { Name: "PART_ContentPresenter" }
            || TemplatedControl.GetIsTemplateFocusTarget(c));

    public override void Render(DrawingContext context) {
        var face = _face ?? _target;
        var radius = face switch {
            Border border => border.CornerRadius,
            ContentPresenter presenter => presenter.CornerRadius,
            TemplatedControl templated => templated.CornerRadius,
            _ => default,
        };
        var origin = face.TranslatePoint(default, _target) ?? default;
        var edge = new Rect(origin, face.Bounds.Size);
        var brush = AppPalette.Brush("KcapFocusRingBrush");
        if (_viewport is { } viewport) {
            using var clip = context.PushClip(viewport);
            Draw(context, edge, radius, brush);
        } else {
            Draw(context, edge, radius, brush);
        }
    }

    internal static void Draw(DrawingContext context, Rect edge, CornerRadius radius, IBrush brush) {
        const double offset = Gap + Stroke / 2;
        var rect = new RoundedRect(edge.Inflate(offset), new CornerRadius(
            radius.TopLeft + offset, radius.TopRight + offset,
            radius.BottomRight + offset, radius.BottomLeft + offset));
        context.DrawRectangle(null, new Pen(brush, Stroke), rect);
    }
}
