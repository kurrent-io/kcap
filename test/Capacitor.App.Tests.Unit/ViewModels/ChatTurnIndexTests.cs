using Capacitor.App.ViewModels;
using TUnit.Assertions.Enums;

namespace Capacitor.App.Tests.Unit.ViewModels;

public sealed class ChatTurnIndexTests {
    [Test]
    public async Task Outline_rows_lead_with_a_prompts_words_and_name_each_day_once() {
        var stamp = new ChatTimestamp("Oct 20, 09:05", "2026-10-20 09:05:00") { Day = "Oct 20", Clock = "09:05" };
        var index = new ChatTurnIndex();
        index.Append([new UserTurnItem("Review the patch", time: stamp), new ShellCommandItem("git status")], hasOlder: false);
        var prompt = new Capacitor.App.Views.ChatTurnOutlineEntry(index.Starts[0], StartsDay: true);
        var shell = new Capacitor.App.Views.ChatTurnOutlineEntry(index.Starts[1]);

        await Assert.That(prompt.Number).IsEqualTo("1");
        await Assert.That(prompt.Summary).IsEqualTo("Review the patch");
        await Assert.That(prompt.When).IsEqualTo("Oct 20 09:05");
        await Assert.That((prompt with { StartsDay = false }).When).IsEqualTo("09:05");
        await Assert.That(shell.Number).IsEqualTo("");
        await Assert.That(shell.Summary).IsEqualTo("Shell command · git status");
    }

    [Test]
    public async Task A_prompt_whose_text_starts_beyond_the_preview_scan_is_not_called_empty() {
        var index = new ChatTurnIndex();
        index.Append([new UserTurnItem(new string(' ', 401) + "deploy notes"), new UserTurnItem("   ")], hasOlder: false);

        await Assert.That(index.Starts.Select(entry => entry.Detail)).IsEquivalentTo(["…", "Empty prompt"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Outputs_after_standalone_events_are_listed_as_agent_output_even_when_a_prompt_is_loaded() {
        var rows = new ChatItemViewModel[] {
            new AssistantTextItem("Reply from earlier history"),
            new UserTurnItem("Review the patch"),
            new ShellCommandItem("git status"),
            new AssistantTextItem("Resumed reply"),
            new UserTurnItem("Try again", undelivered: true),
            new AssistantTextItem("Final reply"),
            new SystemNoteItem("", SystemNoteItem.InterruptedLabel),
        };
        var index = new ChatTurnIndex();
        index.Append(rows, hasOlder: true);

        // A number counted from the first loaded prompt would change as older pages load.
        await Assert.That(index.Starts.Select(entry => entry.Title)).IsEquivalentTo(
            ["Continued turn", "Prompt", "Shell command", "Agent output", "Undelivered prompt", "Agent output"]);
        await Assert.That(index.Starts.Select(entry => entry.Detail)).IsEquivalentTo(
            ["Reply from earlier history", "Review the patch", "git status", "Resumed reply", "Try again", "Final reply"]);
        await Assert.That(index.Prompts).IsEqualTo(1);

        var partialTool = new ChatTurnIndex();
        partialTool.Append([new AssistantThinkingItem("checking"), new UserTurnItem("Next prompt")], hasOlder: true);
        var continued = new Capacitor.App.Views.ChatTurnOutlineEntry(partialTool.Starts[0]);
        var nextPrompt = new Capacitor.App.Views.ChatTurnOutlineEntry(partialTool.Starts[1]);
        await Assert.That(continued.Summary).IsEqualTo("Continued turn");
        await Assert.That(continued.IsQuiet).IsTrue();
        await Assert.That(nextPrompt.IsQuiet).IsFalse();
    }

    [Test]
    public async Task A_row_belongs_to_the_turn_that_starts_at_or_before_it() {
        var rows = new ChatItemViewModel[] {
            new UserTurnItem("First"),
            new AssistantTextItem("First reply"),
            new SystemNoteItem("Summary", SystemNoteItem.CompactSummaryLabel),
            new UserTurnItem("Second"),
            new AssistantTextItem("Second reply"),
        };
        var index = new ChatTurnIndex();
        index.Append(rows, hasOlder: false);

        await Assert.That(Enumerable.Range(0, rows.Length).Select(row => index.Starts[index.StartAt(row)].Row))
            .IsEquivalentTo([rows[0], rows[0], rows[0], rows[3], rows[3]]);
        await Assert.That(index.Starts.Select(entry => entry.Number)).IsEquivalentTo([1, 2]);
    }

    [Test]
    public async Task Turns_folded_into_one_header_give_the_header_and_the_row_after_it_the_last_of_them() {
        var first = new UserTurnItem("First");
        var second = new UserTurnItem("Second");
        var fold = new ChatTopicItem(_ => { }, (_, _) => { });
        fold.Fold([first, new AssistantTextItem("First reply"), second, new AssistantTextItem("Second reply")], "Two turns");
        var rows = new ChatItemViewModel[] { new UserTurnItem("Opening"), fold, new AssistantTextItem("After the fold") };
        var index = new ChatTurnIndex();
        index.Append(rows, hasOlder: false);

        await Assert.That(index.Starts[index.StartAt(1)].Row).IsSameReferenceAs(second);
        await Assert.That(index.Starts[index.StartAt(2)].Row).IsSameReferenceAs(second);
        await Assert.That(index.StartAt(-1)).IsEqualTo(-1);
    }
}
