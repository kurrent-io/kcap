using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Views;

/// The right-click menu over a list's rows, the controls carrying `rowClass`. Anchored to the list rather
/// than a row, because a live re-sort recycles row containers and would close a menu owned by one.
/// The row it opened on carries `menuOpen` until it closes, so the row stays highlighted.
public sealed class RowMenu {
    public const string OpenClass = "menuOpen";

    readonly Control _list;
    readonly string _rowClass;
    readonly Func<object?, IReadOnlyList<RowMenuItem>> _itemsFor;
    readonly Flyout _flyout = new() {
        Placement = PlacementMode.AnchorAndGravity, PlacementAnchor = PopupAnchor.TopLeft, PlacementGravity = PopupGravity.BottomRight,
    };
    readonly ItemsControl _items = new() { Margin = new(6), MinWidth = 188 };
    Control? _anchor;

    public RowMenu(Control list, string rowClass, Func<object?, IReadOnlyList<RowMenuItem>> itemsFor) {
        _list = list;
        _rowClass = rowClass;
        _itemsFor = itemsFor;
        _items.ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Spacing = 2 });
        _items.ItemTemplate = new FuncDataTemplate<RowMenuItem>((item, _) =>
            item.StartsGroup ? new StackPanel { Spacing = 2, Children = { _list.ChoiceSeparator(), ItemButton(item) } } : ItemButton(item));
        _flyout.FlyoutPresenterClasses.Add("kcapPanel");
        _flyout.Content = _items;
        // Focused once the items are realized, so Escape reaches the menu; a keyboard-opened menu rings its first item.
        _flyout.Opened += (_, _) => Dispatcher.UIThread.Post(
            () => FlyoutKeyboard.FocusFirstItem(_items, InputModality.Method(NavigationMethod.Directional)), DispatcherPriority.Loaded);
        _flyout.Closed += (_, _) => _anchor?.Classes.Remove(OpenClass);
        _items.AddHandler(InputElement.KeyDownEvent,
            (_, e) => FlyoutKeyboard.DismissOnEscape(_flyout, (Control?)_anchor ?? _list, e, InputModality.Method(NavigationMethod.Directional)), RoutingStrategies.Bubble);
        list.AddHandler(Control.ContextRequestedEvent, OnContextRequested);
    }

    void OnContextRequested(object? sender, ContextRequestedEventArgs e) {
        var row = (e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<Control>().FirstOrDefault(b => b.Classes.Contains(_rowClass));
        if (row is null) return;
        e.Handled = true;
        var items = _itemsFor(row.DataContext);
        if (items.Count == 0) return;
        _anchor?.Classes.Remove(OpenClass);
        _anchor = row;
        row.Classes.Add(OpenClass);
        _items.ItemsSource = items;
        var fromPointer = e.TryGetPosition(_list, out _);
        var belowRow = fromPointer ? default : row.TranslatePoint(new Point(0, row.Bounds.Height), _list) ?? default;
        _flyout.HorizontalOffset = belowRow.X;
        _flyout.VerticalOffset = belowRow.Y;
        _flyout.ShowAt(_list, showAtPointer: fromPointer);
    }

    static AppIcon Icon(RowMenuItem item) {
        var icon = new AppIcon { Kind = item.Icon, Size = 14 };
        if (item.IconBrushKey is { } key && Application.Current?.FindResource(key) is Avalonia.Media.IBrush brush) icon.Foreground = brush;
        return icon;
    }

    Button ItemButton(RowMenuItem item) {
        var button = new Button {
            Content = new StackPanel {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                Children = {
                    Icon(item),
                    new TextBlock { Text = item.Label, VerticalAlignment = VerticalAlignment.Center },
                },
            },
        };
        button.Classes.Add("kcapGhost");
        button.Classes.Add("kcapMenuRow");
        Avalonia.Automation.AutomationProperties.SetName(button, item.Label);
        button.Click += (_, e) => {
            _flyout.Hide();
            item.Run();
            e.Handled = true;
        };
        return button;
    }
}
