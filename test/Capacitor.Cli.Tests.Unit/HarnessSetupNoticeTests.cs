using Capacitor.Cli.Core;

namespace Capacitor.Cli.Tests.Unit;

public class HarnessSetupNoticeTests {
    [Test]
    [Arguments("mcp")]
    [Arguments("watch")]
    [Arguments("daemon")]
    [Arguments("muse-assistant")]
    [Arguments("ide")]
    public async Task Machine_facing_commands_never_get_the_setup_notice(string command) {
        await Assert.That(HarnessSetupNotice.ShouldNotify(command, _ => null)).IsFalse();
    }

    [Test]
    public async Task A_human_command_still_gets_it() {
        await Assert.That(HarnessSetupNotice.ShouldNotify("recap", _ => null)).IsTrue();
    }

    [Test]
    public async Task A_headless_agent_kcap_runs_does_not_get_it() {
        await Assert.That(HarnessSetupNotice.ShouldNotify("recap", k => k == HostedAgent.SkipVar ? "1" : null)).IsFalse();
    }
}
