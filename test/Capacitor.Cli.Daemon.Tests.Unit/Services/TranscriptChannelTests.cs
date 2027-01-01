using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

public class TranscriptChannelTests {
    [Test]
    public async Task An_envelope_that_gives_way_is_counted() {
        var channel = new TranscriptChannel(1);

        channel.Writer.TryWrite(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "a"));
        channel.Writer.TryWrite(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "b"));

        await Assert.That(channel.Dropped).IsEqualTo(1);
        await Assert.That(channel.Reader.TryRead(out var kept) ? kept.Text : null).IsEqualTo("b");
    }
}
