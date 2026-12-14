using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Capacitor.App.Views;
using Capacitor.Cli.Core.WorkItems;

namespace Capacitor.App.Tests.Unit.Views;

[NotInParallel("AvaloniaSession")]
public class SessionUsageChipSmokeTests {
    static readonly SessionStatsDto Stats = new() {
        TokenUsageByModel = [new SessionModelTokensDto { Model = "opus", InputTokens = 403_500, OutputTokens = 94_200 }],
        CurrentContextTokens = 62_000, CurrentContextWindow = 200_000, EstimatedCostUsd = 6.03,
    };

    /// The title bar carries usage only while the work-context pane that also shows it is hidden,
    /// and a click opens the pane's usage card over the chat.
    [Test]
    public Task The_title_bar_shows_usage_while_the_pane_is_hidden_and_opens_the_card() => AvaloniaSession.DispatchAsync(async () => {
        var read = DocsShotScenes.PaymentsWorkContextInFull() with { Summary = new SessionSummaryDto { SessionId = "s1", Stats = Stats } };
        await using var scene = await DocsShotScenes.MainWindowAsync(workContext: read);
        var window = (MainWindow)scene.Window;
        window.Width = 1600;
        window.Height = 900;
        window.Show();
        Settle(window);
        Button? Chip() => window.GetLogicalDescendants().OfType<Button>().SingleOrDefault(b => b.Name == "UsageChipButton");
        for (var i = 0; i < 200 && (Chip() is not { } found || AutomationProperties.GetName(found)?.Contains("$6.03") != true); i++) {
            Settle(window);
            await Task.Delay(5);
        }
        var chip = Chip()!;
        var host = window.GetLogicalDescendants().OfType<SessionUsageChip>().Single();
        // A hidden host never attaches its button, which then reports only its own visibility.
        bool Shown() => host.IsEffectivelyVisible && chip.IsEffectivelyVisible;

        await Assert.That(Shown()).IsFalse();

        window.Panes.ContextCollapsed = true;
        Settle(window);
        await Assert.That(Shown()).IsTrue();
        await Assert.That(AutomationProperties.GetName(chip)).IsEqualTo("Usage: Context window 31%, 62k of 200k tokens, 138k left. Estimated cost $6.03");

        chip.Focus(NavigationMethod.Tab);
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Settle(window);
        var card = chip.Flyout is Flyout { Content: Control content }
            ? content.GetLogicalDescendants().OfType<SessionUsageView>().FirstOrDefault()
            : null;
        await Assert.That(chip.Flyout!.IsOpen).IsTrue();
        await Assert.That(card?.IsEffectivelyVisible).IsTrue();

        window.Panes.ContextCollapsed = false;
        Settle(window);
        await Assert.That(Shown()).IsFalse();
        await Assert.That(chip.Flyout.IsOpen).IsFalse();
        return true;
    });

    static void Settle(Window window) {
        for (var i = 0; i < 20; i++) {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            window.UpdateLayout();
        }
    }
}
