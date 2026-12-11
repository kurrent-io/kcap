using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Threading;
using Capacitor.App.Views;
using static Capacitor.App.Tests.Unit.AvaloniaSession;

namespace Capacitor.App.Tests.Unit.Views;

public class FoldPanelTests {
    sealed record Item(bool Open);

    /// Where the window shows motion, a fold on the same item slides shut, so its child stays on screen until the
    /// motion ends; without motion, or arriving with a new data context as a recycled row's does, it hides at once.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_fold_slides_on_its_own_item_with_motion_and_snaps_otherwise() {
        await RunOnUiAsync(async () => {
            var panel = new FoldPanel { Child = new Border { Height = 40 }, DataContext = new Item(true) };
            panel.Bind(FoldPanel.IsOpenProperty, new ReflectionBinding(nameof(Item.Open)));
            var window = new Window { Content = panel, Width = 200, Height = 200 };
            try {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                panel.DataContext = new Item(false);
                await Assert.That(panel.IsVisible).IsFalse();

                panel.DataContext = new Item(true);
                await Assert.That(panel.IsVisible).IsTrue();
                window.UpdateLayout();

                panel.IsOpen = false;
                await Assert.That(panel.IsVisible).IsFalse();

                panel.IsOpen = true;
                window.Classes.Add(DesktopModernChrome.MotionClass);
                window.UpdateLayout();
                panel.IsOpen = false;
                await Assert.That(panel.IsVisible).IsTrue();
            } finally { window.Close(); }
        });
    }
}
