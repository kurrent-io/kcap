using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.Pages.WorkItemPage;
using Capacitor.App.Views.Pages;

namespace Capacitor.App.Views;

/// Animates a work item page docking beside its main chat or expanding over the main area. Expanding spreads the docked
/// pane over its chat, then swaps in the page; docking swaps in the docked pane spread, then folds it back.
public sealed class WorkItemDockTransition(TopLevel window, ContentControl pageHost, ContentControl workspaceHost) {
    int _moving;
    WorkItemPageViewModel? _page;
    Rect? _resizeSpot;

    public IDisposable Track(MainWindowViewModel vm) {
        vm.PageDockTransition = RunAsync;
        window.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        return Disposable.Create(() => {
            vm.PageDockTransition = null;
            window.RemoveHandler(InputElement.PointerPressedEvent, OnPressed);
        });
    }

    async Task RunAsync(WorkItemPageViewModel page, bool dock, Action change) {
        _moving++;
        _page = page;
        _resizeSpot = ResizeSpot() ?? _resizeSpot;
        try {
            if (dock) {
                change();
                if (DetailsPaneSpan.Of(workspaceHost.Presenter?.Child) is not { } docked) return;
                docked.Spread();
                // Once the new docked page has painted, or the fold runs while it builds and shows half done.
                await NextFrame();
                await NextFrame();
                await docked.FoldAsync();
                docked.Settle();
                return;
            }
            var span = DetailsPaneSpan.Of(workspaceHost.Presenter?.Child);
            if (span is not null) await span.SpreadAsync();
            change();
            span?.Settle();
        } finally {
            // Hit-testing catches up a frame or two after the page settles.
            await NextFrame();
            await NextFrame();
            _moving--;
        }
    }

    // While the page moves between hosts or its pane slides, Avalonia hit-tests it by bounds cached from earlier frames,
    // so a press on its resize button can land on whatever was there; such a press goes to the page.
    void OnPressed(object? sender, PointerPressedEventArgs e) {
        if (_moving == 0 || _page is not { } page || _resizeSpot is not { } spot || !spot.Contains(e.GetPosition(window))
            || !e.GetCurrentPoint(window).Properties.IsLeftButtonPressed
            || (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is { Name: "ResizeButton" }) return;
        e.Handled = true;
        page.ResizeCommand.Execute().Subscribe();
    }

    Rect? ResizeSpot() {
        static Button? Visible(ContentControl? host) =>
            (host?.Presenter?.Child as WorkItemPageView)?.ResizeButton is { IsEffectivelyVisible: true } button ? button : null;
        var button = Visible(pageHost) ?? Visible(workspaceHost.Presenter?.Child switch {
            WorkspaceView local => local.DockedPageHost,
            RemoteSessionView remote => remote.DockedPageHost,
            _ => null,
        });
        return button?.TranslatePoint(default, window) is { } at ? new Rect(at, button.Bounds.Size) : null;
    }

    Task NextFrame() {
        var frame = new TaskCompletionSource();
        window.RequestAnimationFrame(_ => frame.SetResult());
        return frame.Task;
    }
}
