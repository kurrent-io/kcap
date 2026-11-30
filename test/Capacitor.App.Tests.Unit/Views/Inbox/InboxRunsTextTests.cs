using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels.Inbox;
using Capacitor.App.Views.Inbox;

namespace Capacitor.App.Tests.Unit.Views.Inbox;

/// A notification line is drawn by two stacked blocks, one per kind, with the other hidden. A hidden block
/// that holds a link button must not apply the button's template from inside a render pass: Avalonia 12.2
/// treats a hidden TextBlock as measured, so its first render measures the button and aborts the app with
/// "Visual was invalidated during the render pass" (AvaloniaUI/Avalonia#22339).
[NotInParallel("AvaloniaSession")]
public class InboxRunsTextTests {
    static readonly InboxRun[] Linked = [new("Pavel passed you ", InboxRunStyle.Plain, null), new("a pass", InboxRunStyle.Strong, "https://example.test/p1")];

    [Test]
    public Task A_hidden_block_with_a_link_renders_and_its_link_works_once_shown() => AvaloniaSession.RunOnUiAsync(async () => {
        var hidden = new InboxRunsText { IsVisible = false, Runs = Linked };
        var shown = new InboxRunsText { Runs = Linked };
        var window = new Window { Width = 400, Height = 200, Content = new Panel { Children = { hidden, shown } } };
        try {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }

            hidden.IsVisible = true;
            shown.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }

            var link = hidden.GetVisualDescendants().OfType<Button>().Single();
            await Assert.That(link.IsEffectivelyVisible).IsTrue();
            await Assert.That(link.CommandParameter).IsEqualTo("https://example.test/p1");
        } finally { window.Close(); }
    });
}
