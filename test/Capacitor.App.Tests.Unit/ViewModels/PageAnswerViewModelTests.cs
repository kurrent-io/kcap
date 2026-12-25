using System.Text.Json;
using Capacitor.App.ViewModels;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// What the viewer is shown of an answer: everything the page put in it, or how much was left out.
public class PageAnswerViewModelTests {
    static PageAnswerViewModel Answer(string payload) => new(JsonElement.Parse(payload), new FakeTimeProvider(), _ => { }, () => { });

    [Test]
    [Arguments("\"plain\"", "plain")]
    [Arguments("[\"a\",\"b\"]", "a, b")]
    [Arguments("4", "4")]
    [Arguments("true", "Yes")]
    [Arguments("null", "")]
    [Arguments("{\"x\":[1]}", "{\"x\":[1]}")]
    [Arguments("\"\\uD800\"", "\"\\uD800\"")]
    public async Task Each_value_is_shown_as_text(string value, string shown) {
        using var answer = Answer($$"""{"f":{{value}}}""");
        await Assert.That(answer.Fields.Single()).IsEqualTo(new PageAnswerField("f", shown));
    }

    [Test]
    public async Task An_answer_that_is_not_an_object_is_still_shown() {
        using var answer = Answer("\"yes\"");
        await Assert.That(answer.Fields.Single()).IsEqualTo(new PageAnswerField("Answer", "yes"));
    }

    [Test]
    public async Task An_empty_answer_says_so() {
        using var answer = Answer("{}");
        await Assert.That(answer.IsEmpty).IsTrue();
    }

    [Test]
    public async Task What_is_left_out_of_a_huge_answer_is_counted() {
        using var many = Answer($"{{{string.Join(",", Enumerable.Range(0, 150).Select(i => $"\"f{i}\":1"))}}}");
        await Assert.That(many.Fields[^1]).IsEqualTo(new PageAnswerField("Not shown", "50 more fields"));

        using var lengthy = Answer($$"""{"f":"{{new string('a', 5000)}}"}""");
        await Assert.That(lengthy.Fields.Single().Value).EndsWith("… (904 more characters)");
    }
}
