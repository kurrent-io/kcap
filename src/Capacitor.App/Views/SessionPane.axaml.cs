using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Capacitor.App.ViewModels;
using ReactiveUI.Reactive;

namespace Capacitor.App.Views;

/// One session's workspace in the window's pane layout, and a place a session dragged from the rail can land.
public partial class SessionPane : UserControl {
    public static readonly StyledProperty<bool> IsSplitProperty = AvaloniaProperty.Register<SessionPane, bool>(nameof(IsSplit));

    public SessionPane() {
        InitializeComponent();
        CloseCommand = ReactiveCommand.Create(() => CloseRequested?.Invoke(this));
        AddHandler(PointerPressedEvent, (_, _) => Activated?.Invoke(this), RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// Whether other panes share the window: only then can this one close.
    public bool IsSplit {
        get => GetValue(IsSplitProperty);
        set => SetValue(IsSplitProperty, value);
    }

    public ICommand CloseCommand { get; }

    public ISessionWorkspace? Workspace {
        get => WorkspaceHost.Content as ISessionWorkspace;
        set => WorkspaceHost.Content = value;
    }

    public event Action<SessionPane>? Activated;

    public event Action<SessionPane>? CloseRequested;

    /// The side a drop at <paramref name="at"/> splits toward, or null for this pane itself. Near an edge
    /// with no room for two panes, it is this pane.
    public Dock? ZoneAt(Point at) {
        var (width, height) = (Bounds.Width, Bounds.Height);
        if (at.X > width * .1 && at.X < width * .9 && at.Y > height * .1 && at.Y < height * .9) return null;
        var side = at.X < width / 3 ? Dock.Left
            : at.X > width * 2 / 3 ? Dock.Right
            : at.Y < height / 2 ? Dock.Top
            : Dock.Bottom;
        var fits = side is Dock.Left or Dock.Right ? width >= 2 * PaneSplit.MinPaneWidth : height >= 2 * PaneSplit.MinPaneHeight;
        return fits ? side : null;
    }

    public void ShowDropZone(Dock? side) {
        var (halfWidth, halfHeight) = (DropArea.Bounds.Width / 2, DropArea.Bounds.Height / 2);
        DropZone.Margin = side switch {
            Dock.Left => new Thickness(0, 0, halfWidth, 0),
            Dock.Right => new Thickness(halfWidth, 0, 0, 0),
            Dock.Top => new Thickness(0, 0, 0, halfHeight),
            Dock.Bottom => new Thickness(0, halfHeight, 0, 0),
            _ => default,
        };
        DropZone.IsVisible = true;
    }

    public void HideDropZone() => DropZone.IsVisible = false;
}
