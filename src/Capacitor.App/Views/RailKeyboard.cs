using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Views;

/// Keyboard movement inside the session rail's lists, each a single Tab stop: Up and Down step
/// through the group headers and rows of both, Home and End jump to either end, Left folds a group (or moves from a
/// row to its header, or from a row's PRs back towards it), Right unfolds a group or steps through a row's PRs.
/// Enter and Space are the buttons' own. Tabbing into a list lands on the open session's row when it shows there.
public static class RailKeyboard {
    const string Header = "railRepoHeader";
    const string WorkItemHeader = "railWorkItemHeader";
    const string Row = "railRow";
    const string PullRequest = "railPr";

    public static void Attach(Control list, params Control[] tabStops) {
        list.AddHandler(InputElement.KeyDownEvent, (_, e) => OnKeyDown(list, e), RoutingStrategies.Bubble);
        foreach (var stop in tabStops)
            stop.AddHandler(InputElement.GotFocusEvent, (_, e) => OnGotFocus(stop, e), RoutingStrategies.Bubble);
    }

    static bool IsHeader(Button button) => button.Classes.Contains(Header) || button.Classes.Contains(WorkItemHeader);

    static List<Button> Stops(Control list) => [
        .. list.GetVisualDescendants().OfType<Button>()
            .Where(b => b is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } && (IsHeader(b) || b.Classes.Contains(Row))),
    ];

    static void OnGotFocus(Control list, FocusChangedEventArgs e) {
        if (e.NavigationMethod != NavigationMethod.Tab || e.Source is not Button entered) return;
        var selected = Stops(list).FirstOrDefault(b => b.Classes.Contains(Row) && b.DataContext is RailSessionViewModel { IsSelected: true });
        if (selected is not null && !ReferenceEquals(selected, entered)) selected.Focus(e.NavigationMethod);
    }

    static void OnKeyDown(Control list, KeyEventArgs e) {
        if (e.Handled || e.KeyModifiers != KeyModifiers.None) return;
        if (TopLevel.GetTopLevel(list)?.FocusManager.GetFocusedElement() is not Button focused) return;
        var stops = Stops(list);
        var strip = focused.Classes.Contains(PullRequest) ? focused.FindAncestorOfType<RailPullRequestStrip>() : null;
        var row = strip is null ? focused : strip.Row;
        var at = row is null ? -1 : stops.IndexOf(row);
        if (at < 0) return;

        Button? target = e.Key switch {
            Key.Down => at + 1 < stops.Count ? stops[at + 1] : null,
            Key.Up => at > 0 ? stops[at - 1] : null,
            Key.Home => stops[0],
            Key.End => stops[^1],
            Key.Left when strip is not null => strip.Links.TakeWhile(l => !ReferenceEquals(l, focused)).LastOrDefault() ?? row,
            Key.Right when strip is not null => strip.Links.SkipWhile(l => !ReferenceEquals(l, focused)).ElementAtOrDefault(1),
            Key.Left when Fold(list, focused, expand: false) => focused,
            Key.Left when !IsHeader(focused) && focused.Classes.Contains(Row) => HeaderOf(focused, stops),
            Key.Right when Fold(list, focused, expand: true) => focused,
            Key.Right when focused.Classes.Contains(Row) => StripOf(focused)?.Links.FirstOrDefault(),
            _ => null,
        };
        if (target is null) {
            // An arrow at either end, or onto nothing, still belongs to the rail rather than the scroller.
            e.Handled = e.Key is Key.Up or Key.Down or Key.Left or Key.Right;
            return;
        }
        if (!ReferenceEquals(target, focused)) target.Focus(InputModality.Method(NavigationMethod.Directional));
        target.BringIntoView();
        e.Handled = true;
    }

    static Button? HeaderOf(Button row, List<Button> stops) =>
        row.GetVisualAncestors().OfType<Control>().Select(c => c.DataContext).OfType<RailGroupViewModel>().FirstOrDefault() is { } group
            ? stops.FirstOrDefault(b => IsHeader(b) && ReferenceEquals(b.DataContext, group)) : null;

    // Folds or unfolds the focused group header; false when it is not a header or already in that state.
    // Folding rebuilds the header, so focus is put back on the group's new header once layout has run.
    static bool Fold(Control list, Button focused, bool expand) {
        if (!IsHeader(focused) || focused.DataContext is not RailGroupViewModel group || group.IsExpanded == expand) return false;
        group.ToggleCommand.Execute().Subscribe();
        Dispatcher.UIThread.Post(() => {
            if (Stops(list).FirstOrDefault(b => IsHeader(b) && ReferenceEquals(b.DataContext, group)) is { IsFocused: false } header)
                header.Focus(InputModality.Method(NavigationMethod.Directional));
        }, DispatcherPriority.Loaded);
        return true;
    }

    // The row and its PRs share the session's container.
    static RailPullRequestStrip? StripOf(Button row) => row.GetVisualParent()?.GetVisualChildren().OfType<RailPullRequestStrip>()
        .FirstOrDefault(s => s.IsEffectivelyVisible);
}
