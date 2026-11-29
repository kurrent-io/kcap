using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Capacitor.App.Tests.Unit.Views;

/// Paints a theme and the default reading preferences for one test, and puts the test app back in
/// its resting state (Light, no reading layout) afterwards.
internal sealed class AppearanceScope : IDisposable {
    readonly DesktopPalette _palette = new(Application.Current!);
    readonly DesktopReadingResources _reading = new(Application.Current!);
    readonly DesktopModernChrome _modern = new(Application.Current!, () => false);

    public void Apply(DesktopTheme theme, DesktopLookAndFeel lookAndFeel = DesktopLookAndFeel.Classic, bool highContrast = false, bool reduceMotion = true) {
        Capacitor.App.Services.ReducedMotion.OverrideForTesting(reduceMotion);
        _palette.SetHigherContrast(highContrast);
        if (!_palette.TryApply(theme)) throw new InvalidOperationException($"Could not apply {theme}");
        _modern.Apply(lookAndFeel, highContrast);
        _reading.Apply(new(HighContrast: highContrast, LookAndFeel: lookAndFeel, ReduceMotion: reduceMotion));
    }

    public void Dispose() {
        Capacitor.App.Services.ReducedMotion.OverrideForTesting(null);
        ResetReading(_reading);
        _modern.Dispose();
        _palette.SetHigherContrast(false);
        _palette.TryApply(DesktopTheme.Light);
    }

    /// Default preferences, and no reading-layout revision for a later test's transcript to react to.
    public static void ResetReading(DesktopReadingResources reading) {
        reading.Apply(new());
        Application.Current!.Resources.Remove("KcapReadingLayout");
    }

    public static void Pump(Window window) {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        window.UpdateLayout();
    }

    public static void Press(Window window, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None) {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        Pump(window);
    }

    public static string[] Text(Control target) {
        if (!ToolTip.GetIsOpen(target) || ToolTip.GetTip(target) is not ToolTip tooltip)
            throw new InvalidOperationException("Structured tooltip is not open.");
        return tooltip.GetVisualDescendants().OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible).Select(text => text.Text!)
            .ToArray();
    }
}
