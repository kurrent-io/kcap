using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Views;

/// Dragging a rail row onto a session pane. In-app rather than the platform's drag and drop, which shows
/// nothing under XWayland and cannot be cancelled on X11.
public sealed class SessionDrag {
    const double Threshold = 4;
    const double GhostOffset = 12;

    readonly RailSessionViewModel _row;
    readonly IPointer _pointer;
    readonly Control _source;
    readonly TopLevel _top;
    readonly OverlayLayer _layer;
    readonly Border _ghost;
    readonly SessionPane? _home;
    SessionPane? _over;
    bool _ended;

    SessionDrag(RailSessionViewModel row, IPointer pointer, Control source, SessionPane? home) {
        _row = row;
        _pointer = pointer;
        _source = source;
        _home = home;
        _top = TopLevel.GetTopLevel(source)!;
        _layer = OverlayLayer.GetOverlayLayer(source)!;
        _ghost = new Border {
            IsHitTestVisible = false,
            MaxWidth = 280,
            Padding = new Thickness(10, 6),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Background = source.Brush("KcapSurfaceRaisedBrush"),
            BorderBrush = source.Brush("KcapBorderBrush"),
            BoxShadow = BoxShadows.Parse("0 4 12 0 #33000000"),
            Child = new TextBlock {
                Text = row.DisplayTitle,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = source.Brush("KcapTextBrush"),
            },
        };
        _layer.Children.Add(_ghost);
        _pointer.Capture(source);
        source.PointerCaptureLost += OnCaptureLost;
        _top.AddHandler(InputElement.KeyDownEvent, CancelOnEscape, RoutingStrategies.Tunnel);
    }

    /// Lets the rows under <paramref name="rail"/> be dragged. <paramref name="home"/> names the pane already
    /// showing a row's session, which offers no drop zone to it.
    public static void Attach(Control rail, Func<RailSessionViewModel, SessionPane?> home, Action<SessionPane, RailSessionViewModel, Dock?> drop) {
        Point? pressedAt = null;
        Button? pressed = null;
        SessionDrag? drag = null;

        rail.AddHandler(InputElement.PointerPressedEvent, (_, e) => {
            pressed = e.GetCurrentPoint(rail).Properties.IsLeftButtonPressed ? RowAt(e.Source) : null;
            pressedAt = pressed is null ? null : e.GetPosition(rail);
        }, RoutingStrategies.Tunnel);

        rail.AddHandler(InputElement.PointerMovedEvent, (_, e) => {
            if (drag is { _ended: true }) drag = null;
            if (drag is null && pressed is { DataContext: RailSessionViewModel row } && pressedAt is { } at
                && Point.Distance(at, e.GetPosition(rail)) >= Threshold) {
                drag = new SessionDrag(row, e.Pointer, pressed, home(row));
                pressed = null;
            }
            drag?.Move(e);
        }, RoutingStrategies.Tunnel);

        rail.AddHandler(InputElement.PointerReleasedEvent, (_, e) => {
            pressed = null;
            pressedAt = null;
            if (drag is not { _ended: false } ended) return;
            // Handled, so the row's button does not take the release as a click.
            e.Handled = true;
            drag = null;
            if (ended.Drop(e) is { } target) drop(target.Pane, ended._row, target.Side);
        }, RoutingStrategies.Tunnel);
    }

    // A row's own button, not one inside it such as its pull request link.
    static Button? RowAt(object? source) =>
        (source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is { } button && button.Classes.Contains("railRow")
            ? button : null;

    void Move(PointerEventArgs e) {
        if (_ended) return;
        var at = e.GetPosition(_layer);
        Canvas.SetLeft(_ghost, Math.Min(at.X + GhostOffset, _layer.Bounds.Width - _ghost.Bounds.Width));
        Canvas.SetTop(_ghost, Math.Min(at.Y + GhostOffset, _layer.Bounds.Height - _ghost.Bounds.Height));

        var pane = PaneAt(e);
        if (pane != _over) _over?.HideDropZone();
        _over = pane;
        pane?.ShowDropZone(pane.ZoneAt(e.GetPosition(pane)));
    }

    (SessionPane Pane, Dock? Side)? Drop(PointerEventArgs e) {
        var pane = PaneAt(e);
        End();
        return pane is null ? null : (pane, pane.ZoneAt(e.GetPosition(pane)));
    }

    SessionPane? PaneAt(PointerEventArgs e) =>
        (_top.InputHitTest(e.GetPosition(_top)) as Visual)?.FindAncestorOfType<SessionPane>(includeSelf: true) is { } pane && pane != _home
            ? pane : null;

    void End() {
        if (_ended) return;
        _ended = true;
        _over?.HideDropZone();
        _over = null;
        _layer.Children.Remove(_ghost);
        _source.PointerCaptureLost -= OnCaptureLost;
        _top.RemoveHandler(InputElement.KeyDownEvent, CancelOnEscape);
    }

    void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e) => End();

    // Releasing capture ends the drag through PointerCaptureLost.
    void CancelOnEscape(object? sender, KeyEventArgs e) {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        _pointer.Capture(null);
    }
}
