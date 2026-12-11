using Capacitor.Cli.Core.Harness.Antigravity;
using static Capacitor.Tests.Helpers.ProtobufBytes;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Antigravity;

/// <summary>The vectors follow the layout of agy 1.5 <c>steps.step_payload</c> blobs: step metadata ahead of the tool
/// step (field 140), whose arguments (1) precede its result (2), with the text first and a typed record after it.</summary>
public class AntigravityStepPayloadTests {
    [Test]
    public async Task Reads_the_text_a_tool_step_returned() {
        var payload = Concat(
            Varint(1, 132),
            Message(5, Utf8(12, "8e68c0e6-00b3-48d9-8c99-c71b227d3e00")),
            Message(140,
                Message(1, Utf8(1, "Path"), Utf8(2, "/w/c.txt")),
                Message(2,
                    Utf8(1, "Showing lines 2-3 of 5\n2: c2\n3: c3"),
                    Message(6, Utf8(1, "type.googleapis.com/exa.cortex.core.tools.ReadFile")))));

        await Assert.That(AntigravityStepPayload.ToolResultText(payload)).IsEqualTo("Showing lines 2-3 of 5\n2: c2\n3: c3");
    }

    [Test]
    public async Task A_step_with_no_tool_result_reads_null() {
        await Assert.That(AntigravityStepPayload.ToolResultText(Concat(Varint(1, 15), Message(5, Utf8(12, "x"))))).IsNull();
        await Assert.That(AntigravityStepPayload.ToolResultText(Message(140, Message(1, Utf8(1, "Path"))))).IsNull();
        await Assert.That(AntigravityStepPayload.ToolResultText(Message(140, Message(2, Utf8(1, ""))))).IsNull();
    }

    [Test]
    public async Task A_malformed_payload_reads_null() {
        await Assert.That(AntigravityStepPayload.ToolResultText([])).IsNull();
        await Assert.That(AntigravityStepPayload.ToolResultText([0xff, 0xff, 0xff])).IsNull();
        // A length running past the end of the buffer.
        await Assert.That(AntigravityStepPayload.ToolResultText([0xe2, 0x08, 0x7f, 0x12])).IsNull();
    }

    static byte[] Concat(params byte[][] parts) => [.. parts.SelectMany(p => p)];
}
