using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.VisualTree;
using Capacitor.App.Views;

namespace Capacitor.App.Tests.Unit.Views;

/// A templated control clips to its bounds by default, which cuts a shadow or focus ring drawn outside a rounded
/// rim down to grey slivers in the corners.
[NotInParallel("AvaloniaSession")]
public class ShadowClippingTests {
    static Control Create(string shadowed) => shadowed switch {
        "field"    => new TextBox { Classes = { "kcapField" } },
        "onboardingField" => new TextBox { Classes = { "onboardingField" } },
        "picker"   => new ComboBox { Classes = { "kcapField" } },
        "composer" => new LaunchComposerView(),
        _          => new Button { Classes = { shadowed }, Content = "Action" },
    };

    [Test]
    [Arguments("field")]
    [Arguments("picker")]
    [Arguments("composer")]
    [Arguments("kcapChip")]
    [Arguments("kcapPrimary")]
    [Arguments("onboardingField")]
    [Arguments("onboardingPrimary")]
    [Arguments("onboardingSecondary")]
    public Task Nothing_in_a_focused_control_cuts_the_shadow_it_draws(string shadowed) => AvaloniaSession.RunOnUiAsync(async () => {
        var control = Create(shadowed);
        using var appearance = new AppearanceScope();
        appearance.Apply(DesktopTheme.Light, DesktopLookAndFeel.Modern);
        var window = new Window { Width = 600, Height = 400, Content = new StackPanel { Margin = new Thickness(60), Children = { control } } };
        try {
            window.Show();
            AppearanceScope.Pump(window);
            (control is LaunchComposerView ? control.GetVisualDescendants().OfType<TextBox>().First() : control).Focus(NavigationMethod.Tab);
            AppearanceScope.Pump(window);

            var drawn = control.GetVisualDescendants().Where(v => v is Border { BoxShadow.Count: > 0 } or ContentPresenter { BoxShadow.Count: > 0 }).ToList();
            await Assert.That(drawn).IsNotEmpty();
            var cut = drawn.SelectMany(v => v.GetVisualAncestors().TakeWhile(a => a != control.GetVisualParent()))
                .Where(a => a.ClipToBounds).Select(a => a.GetType().Name).Distinct().ToList();
            await Assert.That(cut).IsEmpty();
        } finally { window.Close(); }
    });
}
