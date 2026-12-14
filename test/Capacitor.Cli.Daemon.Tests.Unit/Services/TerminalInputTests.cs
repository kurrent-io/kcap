using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

public class TerminalInputTests {
    [Test]
    [Arguments("a")]
    [Arguments("1\r")]
    [Arguments("é")]
    [Arguments("\e[200~pasted\e[201~")]
    [Arguments("\e[97u")]
    [Arguments("\ea")]
    [Arguments("\e[B x")]
    public async Task Text_is_seen_outside_an_escape_sequence(string typed) =>
        await Assert.That(TerminalInput.CarriesText(System.Text.Encoding.UTF8.GetBytes(typed))).IsTrue();

    [Test]
    [Arguments("\r")]
    [Arguments("\n")]
    [Arguments("\e[B\r")]
    [Arguments("\e[1;5D")]
    [Arguments("\eOA")]
    [Arguments("\e")]
    [Arguments("\e\r")]
    [Arguments("\u007f\u0003\t")]
    [Arguments("\e[<0;12;5M")]
    [Arguments("\e[")]
    public async Task Moving_deleting_and_submitting_carry_no_text(string typed) =>
        await Assert.That(TerminalInput.CarriesText(System.Text.Encoding.UTF8.GetBytes(typed))).IsFalse();
}
