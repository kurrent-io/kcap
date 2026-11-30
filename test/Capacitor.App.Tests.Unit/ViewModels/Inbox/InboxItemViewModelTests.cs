using Capacitor.App.ViewModels.Inbox;
using Capacitor.Remote.Models;

namespace Capacitor.App.Tests.Unit.ViewModels.Inbox;

/// <summary>One card's own shape: the item it is about, and what a person typed folded to three lines with "More…".</summary>
[NotInParallel("AvaloniaSession")]
public class InboxItemViewModelTests {
    static readonly DateTimeOffset Now = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

    static NotificationRunDto Typed(string text) => new() { Text = text, Verbatim = true };

    static InboxItemViewModel Card(NotificationItemDto dto, List<string>? opened = null) =>
        new(dto with { LogicalId = "lg", Type = "pass_received", UpdatedAt = Now }, Now, url => $"https://kcap.example{url}",
            _ => Task.CompletedTask, _ => Task.CompletedTask, (_, _, _) => Task.FromResult(new InboxAnswerOutcome(true, "")), (opened ?? []).Add);

    /// <summary>The item block names the item and opens it through the same resolver as the card's own link.</summary>
    [Test]
    public async Task The_subject_names_the_item_and_opens_it() => await AvaloniaSession.RunOnUiAsync(async () => {
        var opened = new List<string>();
        var card   = Card(new() { Subject = new() { Kind = "page", Title = "Fatigue", Summary = "What reaches whom", Url = "/pages/pg?pass=p" } }, opened);

        await Assert.That(card.Subject).IsEqualTo(new InboxSubject("page", "Fatigue", "What reaches whom", "https://kcap.example/pages/pg?pass=p"));

        card.OpenSubjectCommand.Execute().Subscribe();

        await Assert.That(opened).IsEquivalentTo(["https://kcap.example/pages/pg?pass=p"]);
        await Assert.That(Card(new()).HasSubject).IsFalse();
    });

    public static IEnumerable<Func<(string Name, NotificationRunDto[] Line, bool Folds)>> FoldCases() {
        yield return () => ("long typed text", [Typed(new string('a', 181))], true);
        yield return () => ("typed text over three lines", [Typed("one\ntwo\nthree\nfour")], true);
        yield return () => ("labelled typed text", [new() { Text = "Note: ", Style = "strong" }, Typed(new string('a', 181))], true);
        yield return () => ("short typed text", [Typed("over to you")], false);
        yield return () => ("long text nobody typed", [new() { Text = new string('a', 400) }], false);
    }

    /// <summary>The card offers "More…", and limits typed text to three lines, only when what a person typed runs past three lines;
    /// text the server wrote never folds.</summary>
    [Test]
    [MethodDataSource(nameof(FoldCases))]
    public async Task Typed_text_folds_to_three_lines(string name, NotificationRunDto[] line, bool folds) => await AvaloniaSession.RunOnUiAsync(async () => {
        var card = Card(new() { Lines = [line] });

        await Assert.That(card.Folds).IsEqualTo(folds).Because(name);
        await Assert.That(card.TypedMaxLines).IsEqualTo(folds ? 3 : 0).Because($"{name}: limited only where More… can open it");
        await Assert.That(card.Lines[0].IsTyped).IsEqualTo(line.Any(r => r.Verbatim)).Because(name);
    });

    /// <summary>"More…" lifts the three-line limit and becomes "Less", which puts it back.</summary>
    [Test]
    public async Task More_opens_the_text_and_Less_folds_it() => await AvaloniaSession.RunOnUiAsync(async () => {
        var card = Card(new() { Lines = [[Typed(new string('a', 300))]] });

        await Assert.That((card.MoreLabel, card.TypedMaxLines)).IsEqualTo(("More…", 3));

        card.ToggleMoreCommand.Execute().Subscribe();
        await Assert.That((card.MoreLabel, card.TypedMaxLines)).IsEqualTo(("Less", 0));

        card.ToggleMoreCommand.Execute().Subscribe();
        await Assert.That((card.MoreLabel, card.TypedMaxLines)).IsEqualTo(("More…", 3));
    });
}
