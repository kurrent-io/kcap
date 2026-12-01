using System.Reactive.Linq;
using Capacitor.App.ViewModels.Composer;
using Capacitor.Cli.Core.Harness;
using TUnit.Assertions.Enums;

namespace Capacitor.App.Tests.Unit.ViewModels.Composer;

public class ParticipantCompletionTests {
    static ParticipantMention Guest(string display) => new(display.ToLowerInvariant(), display, display.ToLowerInvariant(), ReadOnlyEnforced: false);

    static ComposerPicker Picker(string[] guests, string[] files) =>
        new(Observable.Return<ComposerContext?>(new("/repo", HarnessId.Claude)),
            new CommandCompletion(_ => Task.FromResult<IReadOnlyList<Capacitor.Cli.Core.HostedAgentCommand>>([]), _ => '/'),
            new MentionCompletion(_ => Task.FromResult<IReadOnlyList<string>>(files), (_, _) => Task.FromResult<IReadOnlyList<string>>([])),
            new ParticipantCompletion(() => [.. guests.Select(Guest)]));

    [Test]
    public async Task Guests_come_before_files() {
        using var picker = Picker(guests: ["Codex", "Cursor"], files: ["Cursor.cs"]);

        await picker.UpdateAsync("@Cur", 4);

        await Assert.That(picker.Rows[0]).IsTypeOf<ParticipantMention>();
        await Assert.That(picker.Rows.OfType<ParticipantMention>().Select(p => p.Display)).IsEquivalentTo(["Cursor"]);
        await Assert.That(picker.Rows.OfType<FileMention>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task A_display_starting_with_the_query_ranks_before_one_containing_it() {
        var completion = new ParticipantCompletion(() => [Guest("Claude Code"), Guest("Pi"), Guest("Copilot")]);

        var rows = completion.Rows("ask @c", 6)!.Cast<ParticipantMention>().Select(p => p.Display);

        await Assert.That(rows).IsEquivalentTo(["Claude Code", "Copilot"], CollectionOrdering.Matching);
        await Assert.That(completion.Rows("ask @pil", 8)!.Cast<ParticipantMention>().Select(p => p.Display))
            .IsEquivalentTo(["Copilot"]);
    }

    [Test]
    public async Task No_at_query_at_the_caret_lists_nothing() {
        var completion = new ParticipantCompletion(() => [Guest("Codex")]);

        await Assert.That(completion.Rows("email@codex", 11)).IsNull();
        await Assert.That(completion.Rows("@codex now", 10)).IsNull();
    }

    [Test]
    public async Task A_guest_replaces_its_query_with_its_name_and_a_space() {
        await Assert.That(ComposerPicker.Insert(Guest("Codex"), "hey @co there", 7))
            .IsEqualTo(("hey @Codex  there", 11));
    }

    [Test]
    public async Task A_picked_guest_is_reported_with_its_token_span() {
        (ParticipantMention Row, int Start, int Length)? reported = null;
        using var picker = new ComposerPicker(Observable.Return<ComposerContext?>(null),
            new CommandCompletion(_ => Task.FromResult<IReadOnlyList<Capacitor.Cli.Core.HostedAgentCommand>>([]), _ => '/'),
            new MentionCompletion(_ => Task.FromResult<IReadOnlyList<string>>([]), (_, _) => Task.FromResult<IReadOnlyList<string>>([])),
            new ParticipantCompletion(() => []), (row, start, length) => reported = (row, start, length));

        var (_, caret) = ComposerPicker.Insert(Guest("Codex"), "hey @co", 7);
        picker.Picked(Guest("Codex"), caret);

        await Assert.That(reported).IsEqualTo((Guest("Codex"), 4, 6));
    }
}
