using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Core.Tests.Unit.LocalIpc;

public class FrameCodecSignInTests {
    static async Task<LocalFrame> RoundTrip(LocalFrame f) {
        using var ms = new MemoryStream();
        await FrameCodec.WriteAsync(ms, f, CancellationToken.None);
        ms.Position = 0;
        return (await FrameCodec.ReadAsync(ms, CancellationToken.None))!;
    }

    [Test]
    public async Task Sign_in_consent_and_its_ack_round_trip_their_text() {
        var consent = await RoundTrip(LocalFrame.SignInConsent("agent-1"));
        await Assert.That(consent.Type).IsEqualTo(FrameType.SignInConsent);
        await Assert.That(consent.Text).IsEqualTo("agent-1");

        var ack = await RoundTrip(LocalFrame.SignInConsentAck(SignInIpc.NotWaiting));
        await Assert.That(ack.Type).IsEqualTo(FrameType.SignInConsentAck);
        await Assert.That(ack.Text).IsEqualTo("not_waiting");
    }
}
