using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Tests.Unit.ViewModels.Onboarding;
using Capacitor.App.ViewModels.Onboarding;
using Capacitor.App.Views;
using Capacitor.Cli.Core.Telemetry;

namespace Capacitor.App.Tests.Unit.Views.Onboarding;

public class EditionPreselectSmokeTests {
    /// Enter on the page takes the preselected card, so it has to hold focus, not only look selected.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_preselected_local_card_is_marked_and_focused(bool lead) {
        var (marked, focused) = await AvaloniaSession.DispatchAsync(async () => {
            var edition = new EditionStepViewModel(CliTelemetry.Disabled(TimeProvider.System).Funnel, () => null, leadWithLocal: () => lead);
            var vm = new OnboardingViewModel([edition, new FakeWizardStep(WizardStepId.Install)]);
            await vm.PendingEnterForTesting;

            var window = new MainWindow { Onboarding = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var local = window.GetVisualDescendants().OfType<Button>().First(b => b.Name == "LocalEditionButton");
            var result = (local.Classes.Contains("preselected"), local.IsFocused);

            window.Close();
            Dispatcher.UIThread.RunJobs();
            return result;
        });

        await Assert.That(marked).IsEqualTo(lead);
        await Assert.That(focused).IsEqualTo(lead);
    }

    /// The card takes focus itself, so it is ringed for someone who came by key and not after a click.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_preselected_card_is_ringed_only_on_arrival_by_key(bool byKey) {
        var (focused, ringed) = await AvaloniaSession.DispatchAsync(async () => {
            InputModality.Install();
            var before = new Window { Width = 100, Height = 100 };
            before.Show();
            if (byKey) before.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            else before.MouseDown(new Point(50, 50), MouseButton.Left);
            before.Close();

            var edition = new EditionStepViewModel(CliTelemetry.Disabled(TimeProvider.System).Funnel, () => null, leadWithLocal: () => true);
            var vm = new OnboardingViewModel([edition, new FakeWizardStep(WizardStepId.Install)]);
            await vm.PendingEnterForTesting;
            var window = new MainWindow { Onboarding = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var local = window.GetVisualDescendants().OfType<Button>().First(b => b.Name == "LocalEditionButton");
            var result = (local.IsFocused, local.Classes.Contains(":focus-visible"));

            window.Close();
            Dispatcher.UIThread.RunJobs();
            return result;
        });

        await Assert.That(focused).IsTrue();
        await Assert.That(ringed).IsEqualTo(byKey);
    }

    /// The sign-in row is drawn quieter than the cards, and still shows a keyboard user where they are.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Keyboard_focus_shows_on_the_sign_in_row() {
        var (rest, focused) = await AvaloniaSession.DispatchAsync(async () => {
            var edition = new EditionStepViewModel(CliTelemetry.Disabled(TimeProvider.System).Funnel, () => null, leadWithLocal: () => false);
            var vm = new OnboardingViewModel([edition, new FakeWizardStep(WizardStepId.Install)]);
            await vm.PendingEnterForTesting;

            var window = new MainWindow { Onboarding = vm };
            window.Show();
            // Without it the rim is still fading in when it is read.
            window.Classes.Add("reduceMotion");
            Dispatcher.UIThread.RunJobs();
            var row = window.GetVisualDescendants().OfType<Button>().First(b => b.Name == "ExistingWorkspaceButton");
            var surface = row.GetVisualDescendants().OfType<ContentPresenter>().First(c => c.Name == "PART_ContentPresenter");
            var before = (surface.BorderBrush?.ToString(), surface.BoxShadow);
            row.Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            var after = (surface.BorderBrush?.ToString(), surface.BoxShadow);

            window.Close();
            Dispatcher.UIThread.RunJobs();
            return (before, after);
        });

        await Assert.That(focused.Item1).IsNotEqualTo(rest.Item1);
        await Assert.That(focused.BoxShadow).IsNotEqualTo(rest.BoxShadow);
    }
}
