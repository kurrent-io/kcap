using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Tests.Unit.ViewModels;
using Capacitor.App.Views;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.GroupChats;
using static Capacitor.App.Tests.Unit.AvaloniaSession;

namespace Capacitor.App.Tests.Unit.Views;

/// An ask shows the guest it went to; an answer shows its author, and the read-only tag only where it is enforced.
public class GuestItemsViewSmokeTests {
    static ChatProjectionResult Ask() => new([new AcpEventEnvelope(Kind: AcpEventKind.UserMessage, Text: "is this right?",
        ToolKind: ChatDisplayKind.GuestAsk, ToolName: "codex", ToolResult: "Codex")], ["is this right?"], []);

    static ChatProjectionResult Answer(bool enforced) => new([new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "No.",
        ToolKind: ChatDisplayKind.GuestAnswer, ToolName: "codex", ToolResult: "Codex", ToolCallId: Guid.NewGuid().ToString(),
        SessionMode: enforced ? AgentPostures.ReadOnly : null)], [], []);

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(true)]
    [Arguments(false)]
    public Task An_ask_names_its_guest_and_an_answer_its_author(bool enforced) => RunOnUiAsync(async () => {
        await using var h = new ChatPromptHarness("claude");
        await h.ReadyAsync();
        h.Feed.Enqueue(Ask());
        h.Feed.Enqueue(Answer(enforced));
        await h.TickAsync();
        var view = new ChatTabView { DataContext = h.Chat };
        var window = new Window { Content = view, Width = 900, Height = 700 };
        window.Show();
        for (var frame = 0; frame < 10; frame++) {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }

        var recipient = view.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "AskRecipient");
        await Assert.That(AutomationProperties.GetName(recipient)).IsEqualTo("to Codex");
        var tag = view.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "AnswerReadOnlyTag");
        await Assert.That(tag.IsVisible).IsEqualTo(enforced);
        await Assert.That(view.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Codex" && t.IsEffectivelyVisible)).IsTrue();
        window.Close();
    });
}
