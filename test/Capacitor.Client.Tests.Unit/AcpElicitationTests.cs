using Capacitor.Remote.Models;

namespace Capacitor.Client.Tests.Unit;

public class AcpElicitationTests {
    static readonly AcpInteractionOption[] Three = [new() { OptionId = "a", Label = "A" }, new() { OptionId = "b", Label = "B" }, new() { OptionId = "c", Label = "C" }];

    [Test]
    [Arguments(new[] { "a" }, true)]
    [Arguments(new string[0], false)]
    [Arguments(new[] { "a", "b" }, false)]
    [Arguments(new[] { "z" }, false)]
    public async Task A_single_select_question_takes_one_offered_option(string[] picked, bool accepted) {
        var question = new AcpElicitation("Pick", Three, IsMultiSelect: false, null, null);

        await Assert.That(question.Accepts(new AcpAnswer(picked, null))).IsEqualTo(accepted);
    }

    /// <summary>Bounds copied onto a single-select question do not change that it takes exactly one.</summary>
    [Test]
    public async Task A_single_select_question_takes_one_option_whatever_bounds_it_carries() {
        var question = new AcpElicitation("Pick", Three, IsMultiSelect: false, MinSelections: 2, MaxSelections: 3);

        await Assert.That(question.Accepts(new AcpAnswer(["a"], null))).IsTrue();
        await Assert.That(question.Accepts(new AcpAnswer(["a", "b"], null))).IsFalse();
    }

    [Test]
    [Arguments(new[] { "a", "b" }, true)]
    [Arguments(new[] { "a" }, false)]
    [Arguments(new[] { "a", "b", "c" }, false)]
    [Arguments(new[] { "a", "a" }, false)]
    public async Task A_multi_select_question_takes_offered_options_within_its_bounds(string[] picked, bool accepted) {
        var question = new AcpElicitation("Pick", Three, IsMultiSelect: true, MinSelections: 2, MaxSelections: 2);

        await Assert.That(question.Accepts(new AcpAnswer(picked, null))).IsEqualTo(accepted);
    }

    [Test]
    [Arguments(new string[0], "Yes", true)]
    [Arguments(new string[0], "  ", false)]
    [Arguments(new string[0], null, false)]
    [Arguments(new[] { "z" }, "Yes", false)]
    public async Task A_question_without_options_takes_text_and_no_options(string[] picked, string? text, bool accepted) {
        var question = new AcpElicitation("Why?", [], IsMultiSelect: false, null, null);

        await Assert.That(question.Accepts(new AcpAnswer(picked, text))).IsEqualTo(accepted);
    }
}
