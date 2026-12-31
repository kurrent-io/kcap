using Avalonia;
using Avalonia.Controls;

namespace Capacitor.App.Tests.Unit;

public class DesktopModernChromeTests {
    /// Glass without a GPU is a tint with CPU-drawn shadows, so Modern keeps its layout and drops the glass,
    /// in windows opened later and after another appearance change too.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Software_rendering_turns_glass_off_and_keeps_modern() =>
        AvaloniaSession.RunOnUiAsync(async () => {
            using var chrome = new DesktopModernChrome(Application.Current!, () => false);
            chrome.Apply(DesktopLookAndFeel.Modern, highContrast: false);
            var open = new Window();
            var later = new Window();
            try {
                open.Show();
                await Assert.That(open.Classes.Contains(DesktopModernChrome.GlassClass)).IsTrue();

                DesktopModernChrome.NoteSoftwareRendering();
                later.Show();
                chrome.Apply(DesktopLookAndFeel.Modern, highContrast: false);

                foreach (var window in new[] { open, later }) {
                    await Assert.That(window.Classes.Contains(DesktopModernChrome.ModernClass)).IsTrue();
                    await Assert.That(window.Classes.Contains(DesktopModernChrome.GlassClass)).IsFalse();
                    await Assert.That(window.Classes.Contains(DesktopModernChrome.NoGlassClass)).IsTrue();
                }
            } finally {
                open.Close();
                later.Close();
            }
        });

    /// Restyling a window can open a popup or another window while the change is still being applied.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_window_opened_while_the_look_is_applied_takes_it_too() =>
        AvaloniaSession.RunOnUiAsync(async () => {
            using var chrome = new DesktopModernChrome(Application.Current!, () => false);
            var first = new Window();
            var second = new Window();
            try {
                first.Show();
                first.Classes.CollectionChanged += (_, _) => {
                    if (!second.IsVisible) second.Show();
                };
                chrome.Apply(DesktopLookAndFeel.Modern, highContrast: false);

                await Assert.That(first.Classes.Contains(DesktopModernChrome.GlassClass)).IsTrue();
                await Assert.That(second.Classes.Contains(DesktopModernChrome.GlassClass)).IsTrue();
            } finally {
                first.Close();
                second.Close();
            }
        });
}
