using Capacitor.Models.Transcripts.UserMessages;

namespace Capacitor.Models.Transcripts.Tests.Unit.UserMessages;

/// <summary>A message and the row Claude Code records for it agree in the receipt form whatever Claude rewrote, and
/// still disagree on anything it doesn't</summary>
public class ReceiptTextTests {
    [Test]
    [Arguments("one\ntwo\nthree\nfour", "\n\n<pasted_content id=\"c0de\">\none\ntwo\nthree\nfour\n</pasted_content id=\"c0de\">")]
    [Arguments("one\r\ntwo", "one\ntwo")]
    [Arguments("name\tvalue", "name    value")]
    [Arguments("zero\u200Bwidth", "zerowidth")]
    [Arguments("  padded  \n", "padded")]
    [Arguments("first\n\tsecond", "first\n second")]
    [Arguments("nul\0here", "nulhere")]
    public async Task What_Claude_rewrites_reads_the_same(string sent, string recorded) =>
        await Assert.That(ReceiptText.Of(recorded)).IsEqualTo(ReceiptText.Of(sent));

    [Test]
    [Arguments("one\ntwo", "one two")]
    [Arguments("ab", "a b")]
    [Arguments("Run the tests", "run the tests")]
    [Arguments("first\nsecond", "first\n\nsecond")]
    public async Task Anything_else_still_tells_texts_apart(string sent, string recorded) =>
        await Assert.That(ReceiptText.Of(recorded)).IsNotEqualTo(ReceiptText.Of(sent));
}
