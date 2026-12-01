namespace Capacitor.Cli.Daemon.Tests.Unit;

/// Whatever the daemon spawns as kcap (MCP servers handed to agents, hook relays) is its own CLI, not the first kcap on
/// PATH, which may be an older install.
public class DaemonConfigOwnCliTests {
    [Test]
    public async Task The_kcap_command_is_the_cli_beside_the_daemon() {
        var config = new DaemonConfig { KcapCliPath = "/opt/kcap/bin/kcap" };

        await Assert.That(config.CapacitorPath).IsEqualTo("/opt/kcap/bin/kcap");
        await Assert.That(config.OwnCliKnown).IsTrue();
    }

    [Test]
    public async Task Without_a_cli_beside_the_daemon_its_own_kcap_is_unknown() {
        var config = new DaemonConfig { KcapCliPath = null };

        await Assert.That(config.CapacitorPath).IsEqualTo("kcap");
        await Assert.That(config.OwnCliKnown).IsFalse();
    }

    [Test]
    public async Task A_configured_absolute_path_wins() {
        var config = new DaemonConfig { KcapCliPath = "/opt/kcap/bin/kcap", CapacitorPath = "/custom/kcap" };

        await Assert.That(config.CapacitorPath).IsEqualTo("/custom/kcap");
        await Assert.That(config.OwnCliKnown).IsTrue();
    }
}
