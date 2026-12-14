using Capacitor.Models.Transcripts.Harness.Claude;

namespace Capacitor.Models.Transcripts.Tests.Unit.Harness.Claude;

/// <summary>Claude Code records a long or multi-line paste inside a block whose close repeats the open's id. A reader
/// sees the paste's text; anything that only looks like a block stays as typed</summary>
public class ClaudePastedContentTests {
    [Test]
    [Arguments("\n\n<pasted_content id=\"e1b4\">\nYou are a fork\n</pasted_content id=\"e1b4\">\n", "\n\nYou are a fork\n")]
    [Arguments("before\n<pasted_content id=\"p\">\n  keep  \n</pasted_content id=\"p\">\nafter", "before\n  keep  \nafter")]
    [Arguments("<pasted_content id=\"a\">\none\n</pasted_content id=\"a\">\n<pasted_content id=\"b\">\ntwo\n</pasted_content id=\"b\">", "one\ntwo")]
    [Arguments("<pasted_content id=\"a\">\r\none\r\ntwo\r\n</pasted_content id=\"a\">\r\nafter", "one\r\ntwo\r\nafter")]
    [Arguments("<pasted_content id=\"a\">\nuser data\n</pasted_content id=\"b\">", "<pasted_content id=\"a\">\nuser data\n</pasted_content id=\"b\">")]
    [Arguments("why does <pasted_content id=\"a\">x</pasted_content id=\"a\"> stay?", "why does <pasted_content id=\"a\">x</pasted_content id=\"a\"> stay?")]
    [Arguments("<pasted_content id=\"a\">\nno close", "<pasted_content id=\"a\">\nno close")]
    [Arguments("<pasted_content id=\"o\">\n<pasted_content id=\"i\">\nhello\n</pasted_content id=\"i\">\n</pasted_content id=\"o\">", "hello")]
    public async Task A_paste_block_reads_as_its_text_and_anything_else_stays_as_typed(string recorded, string reads) =>
        await Assert.That(ClaudePastedContent.Unwrap(recorded)).IsEqualTo(reads);

    [Test]
    public async Task Text_with_no_paste_comes_back_as_the_same_instance() {
        const string text = "Fix the projector rebuild";

        await Assert.That(ReferenceEquals(ClaudePastedContent.Unwrap(text), text)).IsTrue();
    }
}
