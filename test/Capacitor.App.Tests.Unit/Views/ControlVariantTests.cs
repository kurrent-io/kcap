using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Capacitor.App.Tests.Unit.Views;

/// Each button variant, tested where it is defined, so every button carrying it behaves the same:
/// a readable label, feedback on hover and press, a visible keyboard focus, and a disabled state
/// that reads as disabled and gives no feedback.
[NotInParallel("AvaloniaSession")]
public class ControlVariantTests {
    public static IEnumerable<Func<string>> ButtonVariants() => new[] {
        "kcapPrimary", "kcapChip", "kcapGhost", "kcapDanger", "kcapDangerFill", "acpOption",
        "onboardingPrimary", "onboardingSecondary", "onboardingQuiet", "onboardingLink",
    }.Select(v => (Func<string>)(() => v));

    readonly record struct Look(Color Background, Color Border, Color Foreground, double Opacity, BoxShadows Shadow);

    sealed class Rig : IDisposable {
        public Window Window { get; }
        public Button Button { get; }
        public Color Canvas { get; }

        public Rig(string variant) {
            var canvasKey = variant.StartsWith("onboarding", StringComparison.Ordinal) ? "KcapReadingPaneBrush" : "KcapSurfaceBrush";
            Canvas = ((ISolidColorBrush)Application.Current!.FindResource(canvasKey)!).Color;
            Button = new Button { Content = "Action", Classes = { variant } };
            Window = new Window {
                Width = 320, Height = 160, Background = new SolidColorBrush(Canvas),
                Content = new StackPanel { Margin = new Thickness(40), Children = { new TextBox(), Button } },
            };
            Window.Show();
            Pump();
        }

        public void Pump() {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Window.UpdateLayout();
        }

        Point Centre => Button.TranslatePoint(new Point(Button.Bounds.Width / 2, Button.Bounds.Height / 2), Window)!.Value;

        public void Hover() { Window.MouseMove(Centre); Pump(); }
        public void Press() { Window.MouseMove(Centre); Window.MouseDown(Centre, MouseButton.Left); Pump(); }
        public void Release() { Window.MouseUp(Centre, MouseButton.Left); Window.MouseMove(new Point(1, 1)); Pump(); }
        public void TabFocus() {
            Window.GetVisualDescendants().OfType<TextBox>().First().Focus(NavigationMethod.Pointer);
            Button.Focus(NavigationMethod.Tab);
            Pump();
        }

        public Look Read() {
            var presenter = Button.GetVisualDescendants().OfType<ContentPresenter>().First(p => p.Name == "PART_ContentPresenter");
            var background = Over(Solid(presenter.Background), Canvas);
            return new(background, Over(Solid(presenter.BorderBrush), background), Over(Solid(presenter.Foreground), background), Button.Opacity * presenter.Opacity, presenter.BoxShadow);
        }

        public void Dispose() => Window.Close();
    }

    static Color Solid(IBrush? brush) => brush is ISolidColorBrush s
        ? Color.FromArgb((byte)(s.Color.A * s.Opacity), s.Color.R, s.Color.G, s.Color.B)
        : Colors.Transparent;

    static Color Over(Color top, Color under) {
        var a = top.A / 255.0;
        byte Mix(byte t, byte u) => (byte)Math.Round(t * a + u * (1 - a));
        return Color.FromRgb(Mix(top.R, under.R), Mix(top.G, under.G), Mix(top.B, under.B));
    }

    static double Contrast(Color x, Color y) {
        static double L(Color c) {
            static double Ch(byte v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
            return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
        }
        var (a, b) = (L(x), L(y));
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    [Test]
    [MethodDataSource(nameof(ButtonVariants))]
    public Task The_label_is_readable_at_rest(string variant) => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = new Rig(variant);
        var look = rig.Read();
        await Assert.That(Contrast(look.Foreground, look.Background)).IsGreaterThanOrEqualTo(4.5);
    });

    [Test]
    [MethodDataSource(nameof(ButtonVariants))]
    public Task Hover_and_press_change_what_the_button_shows(string variant) => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = new Rig(variant);
        var rest = rig.Read();
        rig.Hover();
        var hover = rig.Read();
        rig.Press();
        var pressed = rig.Read();
        rig.Release();

        await Assert.That(hover).IsNotEqualTo(rest);
        await Assert.That(pressed).IsNotEqualTo(rest);
        await Assert.That(rig.Read()).IsEqualTo(rest).Because("leaving the button returns it to rest");
    });

    [Test]
    [MethodDataSource(nameof(ButtonVariants))]
    public Task Keyboard_focus_is_visible(string variant) => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = new Rig(variant);
        var rest = rig.Read();
        rig.TabFocus();
        await Assert.That(rig.Button.IsFocused).IsTrue();
        var focused = rig.Read();
        var layer = AdornerLayer.GetAdornerLayer(rig.Button);
        var adorned = layer?.Children.Any(c => c.IsVisible && ReferenceEquals(AdornerLayer.GetAdornedElement(c), rig.Button)) == true;
        await Assert.That(focused != rest || adorned).IsTrue();
    });

    [Test]
    [MethodDataSource(nameof(ButtonVariants))]
    public Task A_click_focuses_without_the_keyboard_outline(string variant) => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = new Rig(variant);
        var rest = rig.Read();
        rig.Press();
        rig.Release();
        await Assert.That(rig.Button.IsFocused).IsTrue();
        var layer = AdornerLayer.GetAdornerLayer(rig.Button);
        var adorned = layer?.Children.Any(c => c.IsVisible && ReferenceEquals(AdornerLayer.GetAdornedElement(c), rig.Button)) == true;
        await Assert.That(adorned).IsFalse();
        await Assert.That(rig.Read()).IsEqualTo(rest);
    });

    [Test]
    public Task Default_keyboard_focus_draws_a_single_thin_outline() => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = new Rig("kcapGhost");
        var layer = AdornerLayer.GetAdornerLayer(rig.Button)!;
        Control? Outline() => layer.Children.SingleOrDefault(child => ReferenceEquals(AdornerLayer.GetAdornedElement(child), rig.Button));

        rig.Press();
        await Assert.That(Outline()).IsNull();
        rig.Release();

        rig.TabFocus();
        var outline = (Border)Outline()!;
        await Assert.That(outline.Child).IsNull();
        await Assert.That(outline.BorderThickness).IsEqualTo(new Thickness(1));
        await Assert.That(Contrast(Over(Solid(outline.BorderBrush), rig.Canvas), rig.Canvas)).IsGreaterThanOrEqualTo(3);
    });

    [Test]
    [Arguments(true, "kcapPrimary")]
    [Arguments(false, "kcapPrimary")]
    [Arguments(true, "kcapDangerFill")]
    [Arguments(false, "kcapDangerFill")]
    public Task The_keyboard_outline_contrasts_with_a_filled_button(bool light, string variant) => AvaloniaSession.RunOnUiAsync(async () => {
        var palette = new DesktopPalette(Application.Current!);
        try {
            await Assert.That(palette.TryApply(light ? DesktopTheme.Light : DesktopTheme.Dark)).IsTrue();
            using var rig = new Rig(variant);
            rig.TabFocus();
            var outline = (Border)AdornerLayer.GetAdornerLayer(rig.Button)!.Children.Single(
                child => ReferenceEquals(AdornerLayer.GetAdornedElement(child), rig.Button));

            double OutlineContrast(Color fill) => Contrast(Over(Solid(outline.BorderBrush), fill), fill);
            await Assert.That(OutlineContrast(rig.Read().Background)).IsGreaterThanOrEqualTo(3);
            rig.Hover();
            await Assert.That(OutlineContrast(rig.Read().Background)).IsGreaterThanOrEqualTo(3);
        } finally {
            palette.TryApply(DesktopTheme.Light);
        }
    });

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public Task Onboarding_primary_focus_ring_contrasts_with_the_filled_button(bool light) => AvaloniaSession.RunOnUiAsync(async () => {
        var app = Application.Current!;
        var palette = new DesktopPalette(app);
        try {
            await Assert.That(palette.TryApply(light ? DesktopTheme.Light : DesktopTheme.Dark)).IsTrue();
            using var rig = new Rig("onboardingPrimary");
            await Assert.That(rig.Window.TryFindResource("KcapModernFilledFocusRing", rig.Window.ActualThemeVariant, out var ring)).IsTrue();
            var expectedRing = (BoxShadows)ring!;
            rig.TabFocus();

            var focused = rig.Read();
            await Assert.That(focused.Shadow).IsEqualTo(expectedRing);
            await Assert.That(Contrast(focused.Border, focused.Background)).IsGreaterThanOrEqualTo(3);

            rig.Hover();
            var hovered = rig.Read();
            await Assert.That(hovered.Shadow).IsEqualTo(expectedRing);
            await Assert.That(Contrast(hovered.Border, hovered.Background)).IsGreaterThanOrEqualTo(3);
        } finally {
            palette.TryApply(DesktopTheme.Light);
        }
    });

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public Task The_keyboard_outline_tracks_when_a_focused_chip_becomes_primary(bool light) => AvaloniaSession.RunOnUiAsync(async () => {
        var palette = new DesktopPalette(Application.Current!);
        try {
            await Assert.That(palette.TryApply(light ? DesktopTheme.Light : DesktopTheme.Dark)).IsTrue();
            using var rig = new Rig("kcapChip");
            rig.TabFocus();
            var outline = (Border)AdornerLayer.GetAdornerLayer(rig.Button)!.Children.Single(
                child => ReferenceEquals(AdornerLayer.GetAdornedElement(child), rig.Button));
            var chipInk = Solid(outline.BorderBrush);

            rig.Button.Classes.Remove("kcapChip");
            rig.Button.Classes.Add("kcapPrimary");
            rig.Pump();
            var fill = rig.Read().Background;
            await Assert.That(rig.Button.IsFocused).IsTrue();
            await Assert.That(Contrast(Over(Solid(outline.BorderBrush), fill), fill)).IsGreaterThanOrEqualTo(3);

            rig.Button.Classes.Remove("kcapPrimary");
            rig.Button.Classes.Add("kcapChip");
            rig.Pump();
            await Assert.That(Solid(outline.BorderBrush)).IsEqualTo(chipInk);
        } finally {
            palette.TryApply(DesktopTheme.Light);
        }
    });

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public Task The_keyboard_outline_tracks_when_send_becomes_idle(bool light) => AvaloniaSession.RunOnUiAsync(async () => {
        var app = Application.Current!;
        var palette = new DesktopPalette(app);
        try {
            await Assert.That(palette.TryApply(light ? DesktopTheme.Light : DesktopTheme.Dark)).IsTrue();
            using var rig = new Rig("kcapPrimary");
            rig.TabFocus();
            var outline = (Border)AdornerLayer.GetAdornerLayer(rig.Button)!.Children.Single(
                child => ReferenceEquals(AdornerLayer.GetAdornedElement(child), rig.Button));
            var filledInk = Solid(outline.BorderBrush);

            rig.Button.Classes.Add("sendIdle");
            rig.Pump();
            await Assert.That(rig.Button.IsFocused).IsTrue();
            foreach (var key in new[] { "KcapBorderBrush", "KcapBorderStrongBrush" }) {
                var idleFill = Solid((IBrush)app.FindResource(key)!);
                await Assert.That(Contrast(Over(Solid(outline.BorderBrush), idleFill), idleFill)).IsGreaterThanOrEqualTo(3);
            }

            rig.Button.Classes.Remove("sendIdle");
            rig.Pump();
            await Assert.That(Solid(outline.BorderBrush)).IsEqualTo(filledInk);
        } finally {
            palette.TryApply(DesktopTheme.Light);
        }
    });

    [Test]
    [MethodDataSource(nameof(ButtonVariants))]
    public Task A_disabled_button_reads_as_disabled_and_gives_no_feedback(string variant) => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = new Rig(variant);
        var enabled = rig.Read();
        rig.Button.IsEnabled = false;
        rig.Pump();
        var disabled = rig.Read();
        rig.Hover();

        var dimmer = disabled.Opacity < enabled.Opacity
            || Contrast(disabled.Foreground, disabled.Background) < Contrast(enabled.Foreground, enabled.Background);
        await Assert.That(dimmer).IsTrue();
        await Assert.That(rig.Read()).IsEqualTo(disabled);
    });

    [Test]
    public Task A_field_shows_keyboard_focus() => AvaloniaSession.RunOnUiAsync(async () => {
        var field = new TextBox { Classes = { "kcapField" } };
        var window = new Window { Width = 320, Height = 120, Content = new StackPanel { Margin = new Thickness(20), Children = { new Button(), field } } };
        window.Show();
        try {
            Dispatcher.UIThread.RunJobs();
            Border Frame() => field.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_BorderElement");
            var rest = Solid(Frame().BorderBrush);
            field.Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            await Assert.That(Solid(Frame().BorderBrush)).IsNotEqualTo(rest);
        } finally { window.Close(); }
    });

    [Test]
    public Task A_field_combo_box_shows_keyboard_focus_and_not_a_click() => AvaloniaSession.RunOnUiAsync(async () => {
        var field = new ComboBox { Classes = { "kcapField" }, ItemsSource = new[] { "One", "Two" }, SelectedIndex = 0 };
        var before = new Button();
        var window = new Window { Width = 320, Height = 120, Content = new StackPanel { Margin = new Thickness(20), Children = { before, field } } };
        window.Show();
        try {
            Dispatcher.UIThread.RunJobs();
            Border Frame() => field.GetVisualDescendants().OfType<Border>().First(b => b.Name == "Background");
            var rest = Solid(Frame().BorderBrush);
            field.Focus(NavigationMethod.Pointer);
            Dispatcher.UIThread.RunJobs();
            await Assert.That(field.IsFocused).IsTrue();
            await Assert.That(Solid(Frame().BorderBrush)).IsEqualTo(rest);

            before.Focus(NavigationMethod.Pointer);
            field.Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            await Assert.That(Solid(Frame().BorderBrush)).IsNotEqualTo(rest);
        } finally { window.Close(); }
    });

    [Test]
    [Arguments(true, DesktopLookAndFeel.Classic)]
    [Arguments(false, DesktopLookAndFeel.Classic)]
    [Arguments(true, DesktopLookAndFeel.Modern)]
    [Arguments(false, DesktopLookAndFeel.Modern)]
    public Task Each_theme_keeps_unchecked_choice_controls_distinguishable_from_their_surface(bool light, DesktopLookAndFeel lookAndFeel) => AvaloniaSession.RunOnUiAsync(async () => {
        var app = Application.Current!;
        var palette = new DesktopPalette(app);
        using var chrome = new DesktopModernChrome(app, () => false);
        var radio = new RadioButton { Content = "Branch" };
        var check = new CheckBox { Content = "Include drafts" };
        var window = new Window { Content = new StackPanel { Children = { radio, check } } };
        try {
            await Assert.That(palette.TryApply(light ? DesktopTheme.Light : DesktopTheme.Dark)).IsTrue();
            chrome.Apply(lookAndFeel, highContrast: false);
            var surface = (ISolidColorBrush)app.FindResource("KcapSurfaceBrush")!;
            window.Background = surface;
            window.Show();
            window.UpdateLayout();
            var outline = radio.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Single(shape => shape.Name == "OuterEllipse");
            var frame = check.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "NormalRectangle");
            await Assert.That(Contrast(Over(Solid(outline.Stroke), surface.Color), surface.Color)).IsGreaterThanOrEqualTo(3.0);
            await Assert.That(Contrast(Over(Solid(frame.BorderBrush), surface.Color), surface.Color)).IsGreaterThanOrEqualTo(3.0);
        } finally {
            window.Close();
            palette.TryApply(DesktopTheme.Light);
        }
    });

    [Test]
    [Arguments(DesktopLookAndFeel.Classic)]
    [Arguments(DesktopLookAndFeel.Modern)]
    public async Task Higher_contrast_strengthens_faded_code_and_preserves_hover_readability(DesktopLookAndFeel lookAndFeel) =>
        await AvaloniaSession.RunOnUiAsync(async () => {
            var app = Application.Current!;
            var palette = new DesktopPalette(app);
            using var chrome = new DesktopModernChrome(app, () => false);
            Color Ink(string key) => ((ISolidColorBrush)app.FindResource(key)!).Color;
            double FadedCodeContrast(string grade) {
                var fill = Over(Ink($"ProgressiveDisclosure{grade}CodeFadeBrush"), Ink("KcapCanvasBrush"));
                return Contrast(Over(Ink($"ProgressiveDisclosure{grade}FadeBrush"), fill), fill);
            }

            try {
                foreach (var theme in new[] { DesktopTheme.Light, DesktopTheme.Dark }) {
                    palette.SetHigherContrast(false);
                    chrome.Apply(lookAndFeel, highContrast: false);
                    await Assert.That(palette.TryApply(theme)).IsTrue();
                    var detail = FadedCodeContrast("Detail");
                    var footnote = FadedCodeContrast("Footnote");
                    palette.SetHigherContrast(true);
                    chrome.Apply(lookAndFeel, highContrast: true);

                    var higherDetail = FadedCodeContrast("Detail");
                    var higherFootnote = FadedCodeContrast("Footnote");
                    await Assert.That(higherDetail).IsGreaterThan(detail);
                    await Assert.That(higherFootnote).IsGreaterThan(footnote);
                    await Assert.That(higherFootnote).IsGreaterThanOrEqualTo(4.5);
                    await Assert.That(higherDetail).IsGreaterThan(higherFootnote);

                    var canvas = Ink("KcapCanvasBrush");
                    var primary = Contrast(Ink("KcapTextBrush"), canvas);
                    var secondary = Contrast(Ink("KcapMutedBrush"), canvas);
                    await Assert.That(secondary).IsGreaterThanOrEqualTo(4.5);
                    await Assert.That(primary).IsGreaterThan(secondary);

                    using var button = new Rig("kcapChip");
                    button.Hover();
                    var hover = button.Read();
                    await Assert.That(Contrast(hover.Foreground, hover.Background)).IsGreaterThanOrEqualTo(4.5);
                }
            } finally {
                palette.SetHigherContrast(false);
                palette.TryApply(DesktopTheme.Light);
            }
        });

    /// Selected text, in a field or in selectable prose, stays readable on its highlight and the highlight
    /// stands out from the field it sits in, in each theme.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public Task Each_theme_keeps_selected_text_readable_and_its_highlight_visible(bool light) => AvaloniaSession.RunOnUiAsync(async () => {
        var app = Application.Current!;
        var palette = new DesktopPalette(app);
        var field = new TextBox { Classes = { "kcapField" }, Text = "Rename me" };
        var prose = new SelectableTextBlock { Text = "Copy me" };
        var window = new Window { Width = 320, Height = 160, Content = new StackPanel { Margin = new Thickness(20), Children = { field, prose } } };
        try {
            await Assert.That(palette.TryApply(light ? DesktopTheme.Light : DesktopTheme.Dark)).IsTrue();
            var surface = ((ISolidColorBrush)app.FindResource("KcapSurfaceBrush")!).Color;
            window.Background = new SolidColorBrush(surface);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var fill = Over(Solid(field.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_BorderElement").Background), surface);
            var presenter = field.GetVisualDescendants().OfType<TextPresenter>().Single();

            foreach (var (highlight, ink, under) in new[] {
                (Over(Solid(presenter.SelectionBrush), fill), Solid(presenter.SelectionForegroundBrush), fill),
                (Over(Solid(prose.SelectionBrush), surface), Solid(prose.SelectionForegroundBrush), surface),
            }) {
                await Assert.That(Contrast(Over(ink, highlight), highlight)).IsGreaterThanOrEqualTo(4.5);
                await Assert.That(Contrast(highlight, under)).IsGreaterThanOrEqualTo(1.3);
            }
        } finally {
            window.Close();
            palette.TryApply(DesktopTheme.Light);
        }
    });

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public Task Modern_variants_keep_label_readability_focus_and_degrade_under_reduced_motion_and_transparency(bool light) =>
        AvaloniaSession.RunOnUiAsync(async () => {
            var theme = light ? DesktopTheme.Light : DesktopTheme.Dark;
            var reducesTransparency = false;
            var app = Application.Current!;
            var palette = new DesktopPalette(app);
            using var chrome = new DesktopModernChrome(app, () => reducesTransparency);
            try {
                Capacitor.App.Services.ReducedMotion.OverrideForTesting(false);
                await Assert.That(palette.TryApply(theme)).IsTrue();
                chrome.Apply(DesktopLookAndFeel.Modern, highContrast: false);

                foreach (var variant in new[] { "kcapPrimary", "kcapChip", "kcapGhost", "kcapDanger", "kcapDangerFill", "acpOption",
                    "onboardingPrimary", "onboardingSecondary", "onboardingQuiet", "onboardingLink" }) {
                    using var rig = new Rig(variant);
                    await Assert.That(rig.Window.Classes.Contains(DesktopModernChrome.ModernClass)).IsTrue();
                    await Assert.That(rig.Window.Classes.Contains(DesktopModernChrome.GlassClass)).IsTrue();
                    await Assert.That(rig.Window.Classes.Contains(DesktopModernChrome.MotionClass)).IsTrue();
                    var rest = rig.Read();
                    await Assert.That(Contrast(rest.Foreground, rest.Background)).IsGreaterThanOrEqualTo(4.5);
                    rig.Hover();
                    var hover = rig.Read();
                    await Assert.That(hover).IsNotEqualTo(rest);
                    await Assert.That(Contrast(hover.Foreground, hover.Background)).IsGreaterThanOrEqualTo(4.5);
                    if (variant is "kcapChip" or "kcapGhost") {
                        await Assert.That(Contrast(hover.Background, rig.Canvas)).IsGreaterThanOrEqualTo(1.22);
                    }
                    rig.Press();
                    await Assert.That(rig.Read()).IsNotEqualTo(rest);
                    rig.Release();
                    await Assert.That(rig.Read()).IsEqualTo(rest);
                    rig.TabFocus();
                    await Assert.That(rig.Button.IsFocused).IsTrue();
                    var focused = rig.Read();
                    var layer = AdornerLayer.GetAdornerLayer(rig.Button);
                    var adorned = layer?.Children.Any(c => c.IsVisible && ReferenceEquals(AdornerLayer.GetAdornedElement(c), rig.Button)) == true;
                    await Assert.That(focused != rest || adorned).IsTrue();
                }

                var backdrop = new Capacitor.App.Views.ModernBackdrop();
                var blur = new Capacitor.App.Views.BackdropBlur();
                var window = new Window { Width = 360, Height = 160, Content = new Panel { Children = { backdrop, blur } } };
                window.Show();
                try {
                    window.UpdateLayout();
                    await Assert.That(backdrop.IsEffectivelyVisible).IsTrue();
                    await Assert.That(blur.IsEffectivelyVisible).IsTrue();

                    reducesTransparency = true;
                    chrome.Apply(DesktopLookAndFeel.Modern, highContrast: false);
                    window.UpdateLayout();
                    await Assert.That(window.Classes.Contains(DesktopModernChrome.ModernClass)).IsTrue();
                    await Assert.That(window.Classes.Contains(DesktopModernChrome.GlassClass)).IsFalse();
                    await Assert.That(window.Classes.Contains(DesktopModernChrome.NoGlassClass)).IsTrue();
                    await Assert.That(backdrop.IsEffectivelyVisible).IsFalse();
                    await Assert.That(blur.IsEffectivelyVisible).IsFalse();

                    reducesTransparency = false;
                    foreach (var look in new[] { DesktopLookAndFeel.Modern, DesktopLookAndFeel.Classic }) {
                        chrome.Apply(look, highContrast: true);
                        window.UpdateLayout();
                        await Assert.That(window.Classes.Contains(DesktopModernChrome.GlassClass)).IsFalse();
                        await Assert.That(window.Classes.Contains(DesktopModernChrome.NoGlassClass)).IsTrue();
                        await Assert.That(blur.IsEffectivelyVisible).IsFalse();
                    }

                    chrome.Apply(DesktopLookAndFeel.Modern, highContrast: false);
                    Capacitor.App.Services.ReducedMotion.OverrideForTesting(true);
                    window.UpdateLayout();
                    await Assert.That(window.Classes.Contains(DesktopModernChrome.NoGlassClass)).IsFalse();
                    await Assert.That(window.Classes.Contains(DesktopModernChrome.MotionClass)).IsFalse();
                    await Assert.That(window.Classes.Contains(DesktopModernChrome.ReduceMotionClass)).IsTrue();
                } finally {
                    window.Close();
                }

                var tallStack = new StackPanel();
                for (var i = 0; i < 20; i++)
                    tallStack.Children.Add(new Border { Height = 28 });
                var scroller = new ScrollViewer { Content = tallStack };
                Capacitor.App.Views.ScrollEdgeFade.SetFadeLength(scroller, 22);
                var scrollWindow = new Window { Width = 240, Height = 160, Content = scroller };
                scrollWindow.Show();
                try {
                    scrollWindow.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    // At top (Offset.Y == 0), top edge is completely crisp (alpha 255) and bottom edge fades out (alpha 0).
                    var topMask = scroller.OpacityMask as LinearGradientBrush;
                    await Assert.That(topMask).IsNotNull();
                    await Assert.That(topMask!.GradientStops[0].Color.A).IsEqualTo((byte)255);
                    await Assert.That(topMask.GradientStops[^1].Color.A).IsEqualTo((byte)0);

                    // Mid-scroll, both top and bottom edges feather out.
                    scroller.Offset = new Vector(0, 120);
                    scrollWindow.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    var midMask = scroller.OpacityMask as LinearGradientBrush;
                    await Assert.That(midMask).IsNotNull();
                    await Assert.That(midMask!.GradientStops[0].Color.A).IsEqualTo((byte)0);
                    await Assert.That(midMask.GradientStops[^1].Color.A).IsEqualTo((byte)0);

                    // Scrolled to bottom, bottom edge becomes completely crisp (alpha 255).
                    scroller.Offset = new Vector(0, scroller.Extent.Height);
                    scrollWindow.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    var endMask = scroller.OpacityMask as LinearGradientBrush;
                    await Assert.That(endMask).IsNotNull();
                    await Assert.That(endMask!.GradientStops[0].Color.A).IsEqualTo((byte)0);
                    await Assert.That(endMask.GradientStops[^1].Color.A).IsEqualTo((byte)255);

                    // Disabling FadeLength clears OpacityMask cleanly.
                    Capacitor.App.Views.ScrollEdgeFade.SetFadeLength(scroller, 0);
                    await Assert.That(scroller.OpacityMask).IsNull();
                } finally {
                    scrollWindow.Close();
                }

                var selectedLabel = new TextBlock { Classes = { "kcapLabel" }, Text = "Only me" };
                var selectedHint = new TextBlock { Classes = { "kcapHint" }, Text = "Nobody else can read them." };
                var otherLabel = new TextBlock { Classes = { "kcapLabel" }, Text = "Everyone" };
                var otherHint = new TextBlock { Classes = { "kcapHint" }, Text = "Readable account-wide." };
                var choices = new ListBox {
                    Classes = { "settingsChoices" },
                    ItemsSource = new Control[] {
                        new StackPanel { Children = { selectedLabel, selectedHint } },
                        new StackPanel { Children = { otherLabel, otherHint } },
                    },
                    SelectedIndex = 0,
                };
                var settingsTabs = new TabControl {
                    Classes = { "settingsSidebar" },
                    ItemsSource = new[] { new TabItem { Header = "Capture", Content = choices } },
                    SelectedIndex = 0,
                };
                var choiceWindow = new Window { Width = 480, Height = 260, Content = settingsTabs };
                choiceWindow.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://kcap-desktop/")) {
                    Source = new Uri("avares://kcap-desktop/Views/SettingsStyles.axaml"),
                });
                choiceWindow.Show();
                try {
                    choiceWindow.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    await Assert.That(selectedLabel.FontWeight).IsEqualTo(FontWeight.SemiBold);
                    await Assert.That(selectedHint.FontWeight).IsEqualTo(FontWeight.Normal);
                    await Assert.That(otherLabel.FontWeight).IsEqualTo(FontWeight.Medium);
                    await Assert.That(otherHint.FontWeight).IsEqualTo(FontWeight.Normal);
                } finally {
                    choiceWindow.Close();
                }
            } finally {
                Capacitor.App.Services.ReducedMotion.OverrideForTesting(null);
                Capacitor.App.Services.ReducedMotion.SetUserPreference(false);
                palette.TryApply(DesktopTheme.Light);
            }
        });

    [Test]
    [MethodDataSource(nameof(ButtonVariants))]
    [Arguments("kcapField")]
    [Arguments("kcapLink")]
    public Task A_button_keeps_the_arrow(string variant) => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = new Rig(variant);
        rig.Hover();
        await Assert.That(rig.Button.Cursor?.ToString() ?? "Arrow").IsEqualTo("Arrow");
    });

    [Test]
    [MethodDataSource(nameof(ButtonVariants))]
    [Arguments("kcapLink")]
    public Task A_button_that_opens_something_shows_the_hand(string variant) => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = new Rig(variant);
        rig.Button.Classes.Add("opens");
        rig.Hover();
        await Assert.That(rig.Button.Cursor?.ToString()).IsEqualTo("Hand");
    });

    [Test]
    public Task A_field_shows_where_it_begins_and_a_readable_placeholder() => AvaloniaSession.RunOnUiAsync(async () => {
        var surface = ((ISolidColorBrush)Application.Current!.FindResource("KcapSurfaceBrush")!).Color;
        var field = new TextBox { Classes = { "kcapField" }, PlaceholderText = "Search" };
        var window = new Window { Width = 320, Height = 120, Background = new SolidColorBrush(surface),
            Content = new StackPanel { Margin = new Thickness(20), Children = { field } } };
        window.Show();
        try {
            Dispatcher.UIThread.RunJobs();
            var frame = field.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_BorderElement");
            var placeholder = field.GetVisualDescendants().OfType<TextBlock>().First(b => b.Name == "PART_Placeholder");
            var fill = Over(Solid(frame.Background), surface);
            var text = Solid(placeholder.Foreground);
            var drawn = Over(Color.FromArgb((byte)(text.A * placeholder.Opacity), text.R, text.G, text.B), fill);

            await Assert.That(Contrast(Over(Solid(frame.BorderBrush), surface), surface)).IsGreaterThanOrEqualTo(3.0);
            await Assert.That(Contrast(drawn, fill)).IsGreaterThanOrEqualTo(4.5);
        } finally { window.Close(); }
    });

    [Test]
    [Arguments(true, DesktopLookAndFeel.Classic, DesktopDensity.Comfortable)]
    [Arguments(false, DesktopLookAndFeel.Classic, DesktopDensity.Comfortable)]
    [Arguments(true, DesktopLookAndFeel.Modern, DesktopDensity.Comfortable)]
    [Arguments(false, DesktopLookAndFeel.Modern, DesktopDensity.Comfortable)]
    [Arguments(true, DesktopLookAndFeel.Classic, DesktopDensity.Compact)]
    [Arguments(false, DesktopLookAndFeel.Modern, DesktopDensity.Compact)]
    public Task A_composer_card_strengthens_its_border_on_hover_and_focus_with_concentric_inner_controls(
            bool light, DesktopLookAndFeel lookAndFeel, DesktopDensity density) => AvaloniaSession.RunOnUiAsync(async () => {
        var app = Application.Current!;
        var palette = new DesktopPalette(app);
        var reading = new DesktopReadingResources(app);
        using var chrome = new DesktopModernChrome(app, () => false);
        var input = new TextBox { Classes = { "kcapEmbedded", "composerInput" } };
        var send = new Button { Content = "Send", Classes = { "kcapPrimary" } };
        var card = new Border {
            Classes = { "composerCard", "attachTarget" },
            Child = new StackPanel { Children = { input, send } },
        };
        var window = new Window {
            Width = 360, Height = 200,
            Content = new StackPanel { Margin = new Thickness(24), Children = { new Button(), card } },
        };
        try {
            Capacitor.App.Services.ReducedMotion.OverrideForTesting(true);
            await Assert.That(palette.TryApply(light ? DesktopTheme.Light : DesktopTheme.Dark)).IsTrue();
            chrome.Apply(lookAndFeel, highContrast: false);
            reading.Apply(new(Density: density, LookAndFeel: lookAndFeel, ReduceMotion: true));
            var pane = ((ISolidColorBrush)app.FindResource("KcapReadingPaneBrush")!).Color;
            window.Background = new SolidColorBrush(pane);
            window.Show();
            AppearanceScope.Pump(window);

            var expectedInner = card.CornerRadius.BottomRight - card.Padding.Right;
            await Assert.That(expectedInner).IsGreaterThan(0);
            await Assert.That(send.CornerRadius).IsEqualTo(new CornerRadius(expectedInner));

            double RimContrast() => Contrast(Over(Solid(card.BorderBrush), pane), pane);
            var rest = RimContrast();
            await Assert.That(rest).IsGreaterThanOrEqualTo(3.0);

            var centre = card.TranslatePoint(new Point(card.Bounds.Width / 2, card.Bounds.Height / 2), window)!.Value;
            window.MouseMove(centre);
            AppearanceScope.Pump(window);
            var hover = RimContrast();
            await Assert.That(hover).IsGreaterThan(rest);

            input.Focus(NavigationMethod.Pointer);
            AppearanceScope.Pump(window);
            var focused = RimContrast();
            await Assert.That(focused).IsGreaterThan(hover);
        } finally {
            window.Close();
            Capacitor.App.Services.ReducedMotion.OverrideForTesting(null);
            AppearanceScope.ResetReading(reading);
            palette.TryApply(DesktopTheme.Light);
        }
    });

    /// Every action rank (primary, danger-fill, chip, ghost, danger) shares one height, padding,
    /// border box, font size and corner radius within its tier and container, across looks and densities.
    [Test]
    [Arguments(DesktopLookAndFeel.Classic, DesktopDensity.Comfortable)]
    [Arguments(DesktopLookAndFeel.Classic, DesktopDensity.Compact)]
    [Arguments(DesktopLookAndFeel.Modern, DesktopDensity.Comfortable)]
    [Arguments(DesktopLookAndFeel.Modern, DesktopDensity.Compact)]
    public Task Action_button_ranks_share_one_geometry_across_looks_and_densities(
            DesktopLookAndFeel lookAndFeel, DesktopDensity density) => AvaloniaSession.RunOnUiAsync(async () => {
        var app = Application.Current!;
        var reading = new DesktopReadingResources(app);
        using var chrome = new DesktopModernChrome(app, () => false);
        string[] ranks = ["kcapPrimary", "kcapDangerFill", "kcapChip", "kcapGhost", "kcapDanger"];

        Button[] MakeRow(string? extraClass = null) => ranks.Select(rank => {
            var button = new Button { Content = "Action", Classes = { rank } };
            if (extraClass is not null) button.Classes.Add(extraClass);
            return button;
        }).ToArray();

        var standard = MakeRow();
        var compact = MakeRow("kcapCompact");
        var inSettingsCard = MakeRow();
        var inTrayCard = MakeRow();
        var inPromptCard = MakeRow();

        static StackPanel Row(Button[] buttons) {
            var panel = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
            foreach (var button in buttons) panel.Children.Add(button);
            return panel;
        }

        var window = new Window {
            Width = 640, Height = 360,
            Content = new StackPanel {
                Margin = new Thickness(16), Spacing = 10,
                Children = {
                    Row(standard),
                    Row(compact),
                    new Border { Classes = { "settingsCard" }, Child = Row(inSettingsCard) },
                    new Border { Classes = { "composerTrayCard" }, Child = Row(inTrayCard) },
                    new Border { Classes = { "chatPromptCard" }, Child = Row(inPromptCard) },
                },
            },
        };
        try {
            chrome.Apply(lookAndFeel, highContrast: false);
            reading.Apply(new(Density: density, LookAndFeel: lookAndFeel, ReduceMotion: true));
            window.Show();
            AppearanceScope.Pump(window);

            async Task AssertUniform(Button[] row, string label) {
                var reference = row[0];
                foreach (var button in row.Skip(1)) {
                    await Assert.That(button.Bounds.Height).IsEqualTo(reference.Bounds.Height).Because($"{label}: height matches primary");
                    await Assert.That(button.Padding).IsEqualTo(reference.Padding).Because($"{label}: padding matches primary");
                    await Assert.That(button.BorderThickness).IsEqualTo(new Thickness(1)).Because($"{label}: border box is 1px");
                    await Assert.That(button.FontSize).IsEqualTo(reference.FontSize).Because($"{label}: font size matches primary");
                    await Assert.That(button.CornerRadius).IsEqualTo(reference.CornerRadius).Because($"{label}: corner radius matches primary");
                }
            }

            await AssertUniform(standard, "standard");
            await AssertUniform(compact, "compact");
            await AssertUniform(inSettingsCard, "settingsCard");
            await AssertUniform(inTrayCard, "composerTrayCard");
            await AssertUniform(inPromptCard, "chatPromptCard");

            if (lookAndFeel == DesktopLookAndFeel.Modern) {
                await Assert.That(standard[0].CornerRadius).IsEqualTo(new CornerRadius(10));
                await Assert.That(inSettingsCard[0].CornerRadius).IsEqualTo(new CornerRadius(8));
                await Assert.That(inTrayCard[0].CornerRadius).IsEqualTo(new CornerRadius(8));
                await Assert.That(inPromptCard[0].CornerRadius).IsEqualTo(new CornerRadius(8));
            }
        } finally {
            window.Close();
            AppearanceScope.ResetReading(reading);
        }
    });
}
