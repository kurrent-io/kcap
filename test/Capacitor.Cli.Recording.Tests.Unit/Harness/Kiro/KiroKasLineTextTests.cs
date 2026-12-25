using Capacitor.Cli.Core;

namespace Capacitor.Cli.Recording.Tests.Unit.Harness.Kiro;

/// <summary>A KAS session's lines, as the watcher reads them to name the session: the person's request out of
/// Crew's envelope, the first reply, and which lines count as a turn.</summary>
public class KiroKasLineTextTests {
    const string Prompt =
        """{"id":"u1","timestamp":"2026-12-14T19:51:48.335Z","payload":{"type":"user","content":"[SESSION CONTEXT -- background reference only, NOT a task to act on.\n[RUNTIME] KiroCrew dashboard\n[END OF SESSION CONTEXT])[CURRENT USER REQUEST -- respond to this]\nRead the README"}}""";

    const string Reply     = """{"id":"a1","timestamp":"2026-12-14T19:51:57.250Z","payload":{"type":"assistant","content":"It is # kcap","operationType":"Say"}}""";
    const string Reasoning = """{"id":"a0","timestamp":"2026-12-14T19:51:55.790Z","payload":{"type":"assistant","content":"...","operationType":"Reasoning"}}""";
    const string TurnStart = """{"id":"t1","timestamp":"2026-12-14T19:51:48.341Z","payload":{"type":"turn_start","turnId":"t1"}}""";

    [Test]
    public async Task The_first_request_is_the_persons_words() {
        await Assert.That(TranscriptLineText.TryExtractUserText(Prompt, "kiro")).IsEqualTo("Read the README");
    }

    /// <summary>A Crew 0.15 headless chat, its envelope trimmed: hook output ahead of the envelope, Crew's
    /// headless-run line ahead of the request.</summary>
    [Test]
    public async Task A_recorded_crew_headless_request_titles_by_the_persons_words() {
        var prompt = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "fixtures", "kiro", "crew-kas-headless-prompt.jsonl")).First();
        var state  = new WatchState();

        TranscriptLineText.SetFirstUserText(state, TranscriptLineText.TryExtractUserText(prompt, "kiro")!, _ => { });

        await Assert.That(state.FirstUserText).IsEqualTo("Reply with the single word HERON-6896 and nothing else");
    }

    [Test]
    public async Task The_first_reply_is_said_text_not_reasoning() {
        await Assert.That(TranscriptLineText.TryExtractAssistantText(Reply, "kiro")).IsEqualTo("It is # kcap");
        await Assert.That(TranscriptLineText.TryExtractAssistantText(Reasoning, "kiro")).IsNull();
    }

    [Test]
    public async Task Only_prompts_and_replies_count_as_turns() {
        await Assert.That(TranscriptLineText.IsEvent(Prompt, "kiro")).IsTrue();
        await Assert.That(TranscriptLineText.IsEvent(Reply, "kiro")).IsTrue();
        await Assert.That(TranscriptLineText.IsEvent(Reasoning, "kiro")).IsFalse();
        await Assert.That(TranscriptLineText.IsEvent(TurnStart, "kiro")).IsFalse();
    }
}
