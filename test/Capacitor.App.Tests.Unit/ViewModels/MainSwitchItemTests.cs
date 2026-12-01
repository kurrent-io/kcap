using Avalonia.Collections;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core;
using static Capacitor.App.Tests.Unit.AvaloniaSession;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// A main agent switch is a divider across the chat, and the reply before it ends there.
public class MainSwitchItemTests {
    static ChatProjectionResult Projected(AcpEventEnvelope envelope) =>
        new([envelope], envelope.Kind == AcpEventKind.UserMessage ? [envelope.Text!] : [], []);

    static ChatProjectionResult Divider(string text, string vendor) =>
        Projected(new AcpEventEnvelope(Kind: AcpEventKind.SystemNote, Text: text, ToolKind: ChatDisplayKind.MainSwitch, ToolName: vendor));

    static ChatProjectionResult Said(string text) => Projected(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: text));

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_main_switch_line_becomes_a_divider() => RunOnUiAsync(async () => {
        await using var h = new ChatPromptHarness("claude");
        await h.ReadyAsync();

        h.Feed.Enqueue(Divider("Codex is now the main agent", "codex"));
        await h.TickAsync();

        var divider = h.Chat.Items[^1] as MainSwitchItem;
        await Assert.That(divider).IsNotNull();
        await Assert.That(divider!.Text).IsEqualTo("Codex is now the main agent");
        await Assert.That(divider.Vendor).IsEqualTo("codex");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_divider_ends_the_reply_before_it() => RunOnUiAsync(async () => {
        await using var h = new ChatPromptHarness("claude");
        await h.ReadyAsync();

        h.Feed.Enqueue(Projected(new AcpEventEnvelope(Kind: AcpEventKind.UserMessage, Text: "go")));
        h.Feed.Enqueue(Said("a"));
        h.Feed.Enqueue(Divider("Codex is now the main agent", "codex"));
        h.Feed.Enqueue(Said("b"));
        await h.TickAsync();

        var said = h.Chat.Items.OfType<AssistantTextItem>().ToList();
        await Assert.That(said.Select(s => s.Text)).IsEquivalentTo(new[] { "a", "b" });
        await Assert.That(said[0].Reply!.Text).IsEqualTo("a");
        await Assert.That(said[1].Reply!.Text).IsEqualTo("b");
        await Assert.That(said[0].EndsReply).IsTrue();
        await Assert.That(said[1].EndsReply).IsTrue();
        await Assert.That(h.Chat.Items.OfType<MainSwitchItem>().Single().Reply).IsNull();
    });

    [Test]
    public async Task Another_system_note_still_stays_inside_its_reply() {
        var items = new AvaloniaList<ChatItemViewModel>();
        items.CollectionChanged += (_, e) => AssistantReplies.Refresh(items, e);
        var a = new AssistantTextItem("a");
        var b = new AssistantTextItem("b");

        items.AddRange([new UserTurnItem("go"), a, new SystemNoteItem("Agent finished"), b]);

        await Assert.That(a.Reply).IsSameReferenceAs(b.Reply);
        await Assert.That(b.Reply!.Text).IsEqualTo("a\n\nb");
        await Assert.That(a.EndsReply).IsFalse();
    }
}
