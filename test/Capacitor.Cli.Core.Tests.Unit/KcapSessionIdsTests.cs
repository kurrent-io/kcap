namespace Capacitor.Cli.Core.Tests.Unit;

/// The derived id is a standard UUIDv5, pinned by the same literals as the server's copy of the rule, so a session reads
/// the same id on both sides.
public class KcapSessionIdsTests {
    [Test]
    [Arguments("3f2504e04f8911d39a0c0305e82c3301", "65b9985f-2565-5aa3-af21-c0a94f0e501b")]
    [Arguments("3F2504E0-4F89-11D3-9A0C-0305E82C3301", "65b9985f-2565-5aa3-af21-c0a94f0e501b")]
    [Arguments("senc1vptdh45epitvqf2ovpurmdnpg3c", "518d3b9c-e81c-53fe-b3a3-4eda431b71b0")]
    [Arguments("sess-1", "86000527-687b-5a3e-9323-dae0236b30ea")]
    [Arguments(" sess-1 ", "86000527-687b-5a3e-9323-dae0236b30ea")]
    [Arguments(null, null)]
    public async Task A_session_id_derives_its_uuid5(string? sessionId, string? expected) =>
        await Assert.That(KcapSessionIds.Derive(sessionId)).IsEqualTo(expected);

    [Test]
    public async Task A_minted_id_is_a_uuid7() =>
        await Assert.That(Guid.Parse(KcapSessionIds.Mint()).Version).IsEqualTo(7);
}
