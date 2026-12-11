using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Capacitor.App.Views;

/// Spreads a session view's details pane over its chat, or folds it back: the pane's left edge moves while the chat
/// keeps its layout underneath, so only the pane reflows.
public sealed class DetailsPaneSpan {
    readonly Panel _pane;
    readonly double _reach;

    DetailsPaneSpan(Panel pane, double reach) {
        _pane = pane;
        _reach = reach;
    }

    /// Null when the view has no open details pane beside a chat.
    public static DetailsPaneSpan? Of(Control? view) {
        var (grid, pane, page) = view switch {
            WorkspaceView local => (local.SplitGrid, local.ContextColumn, local.DockedPageHost),
            RemoteSessionView remote => (remote.SplitGrid, remote.ContextColumn, remote.DockedPageHost),
            _ => default((Grid?, Panel?, Control?)),
        };
        var chat = grid?.ColumnDefinitions[0].ActualWidth ?? 0;
        if (chat <= 0 || pane is not { IsVisible: true }) return null;
        // Past the pane's border too, so the spread page lands exactly where the expanded one draws.
        var border = page?.TranslatePoint(default, pane)?.X ?? 0;
        return new DetailsPaneSpan(pane, chat + border);
    }

    public void Spread() => Cover(_reach);

    public Task SpreadAsync() => RunAsync(0, _reach);

    public Task FoldAsync() => RunAsync(_reach, 0);

    public void Settle() {
        _pane.ClearValue(Layoutable.MarginProperty);
        _pane.ClearValue(Panel.BackgroundProperty);
        _pane.ClearValue(Visual.ZIndexProperty);
    }

    // The end margin is set underneath the animation, which drops its value a frame before Settle.
    Task RunAsync(double from, double to) {
        Cover(to);
        return Motion.Standard.RunAsync(_pane, CancellationToken.None, (Layoutable.MarginProperty, Edge(from), Edge(to)));
    }

    void Cover(double reach) {
        _pane.Background ??= _pane.FindResource("KcapCanvasBrush") as IBrush;
        // Over the splitter, which would otherwise draw a line where the pane's edge was.
        _pane.ZIndex = 1;
        _pane.Margin = Edge(reach);
    }

    static Thickness Edge(double reach) => new(-reach, 0, 0, 0);
}
