using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

public class TranscriptChannelTests {
    [Test]
    public async Task Only_canonical_envelopes_that_give_way_are_counted() {
        var channel = new TranscriptChannel(1);

        channel.Writer.TryWrite(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "partial", Ephemeral: true, ItemId: "i1"));
        channel.Writer.TryWrite(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "a"));
        channel.Writer.TryWrite(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "b"));

        await Assert.That(channel.DroppedCanonical).IsEqualTo(1);
        await Assert.That(channel.Reader.TryRead(out var kept) ? kept.Text : null).IsEqualTo("b");
    }
}
