using Capacitor.Cli.Core.Harness.Kiro;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Kiro;

public class KiroSessionIdTests {
    const string Uuid = "5f76193c-b84c-4a21-b059-444bf6baf0da";

    [Test]
    [Arguments(Uuid)]
    [Arguments("5f76193cb84c4a21b059444bf6baf0da")]
    [Arguments("sess_" + Uuid)]
    public async Task Both_backends_ids_name_the_same_uuid(string raw) {
        await Assert.That(KiroSessionId.Parse(raw)).IsEqualTo(Guid.Parse(Uuid));
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("sess_")]
    [Arguments("sess_not-a-uuid")]
    [Arguments("ses_" + Uuid)]
    public async Task Anything_else_is_no_session(string? raw) {
        await Assert.That(KiroSessionId.Parse(raw)).IsNull();
    }
}
