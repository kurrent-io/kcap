using Capacitor.App.Views;

namespace Capacitor.App.Tests.Unit.Views;

public sealed class InlineCodeTextTests {
    [Test]
    public async Task A_command_in_backticks_becomes_a_code_piece_between_prose() {
        var pieces = InlineCodeText.Split("Retry with `kcap agent resume`, or stop it.");

        await Assert.That(pieces).IsEquivalentTo(new[] {
            ("Retry with ", false), ("kcap agent resume", true), (", or stop it.", false),
        });
    }

    [Test]
    public async Task Copy_without_backticks_stays_one_prose_piece() {
        await Assert.That(InlineCodeText.Split("This session has ended"))
            .IsEquivalentTo(new[] { ("This session has ended", false) });
    }

    [Test]
    public async Task An_unpaired_backtick_is_kept_as_prose() {
        await Assert.That(InlineCodeText.Split("a `b` c ` d"))
            .IsEquivalentTo(new[] { ("a ", false), ("b", true), (" c ` d", false) });
    }
}
