using System.Runtime.InteropServices;

namespace Capacitor.Cli.Daemon.Tests.Unit;

public class DaemonRunnerUncleanExitWordingTests {
    [Test]
    public async Task A_supervised_Windows_daemon_is_told_neither_about_jetsam_nor_to_install_a_service() {
        var (cause, advice) = DaemonRunner.UncleanExitWording(OSPlatform.Windows, supervised: true);

        await Assert.That(cause).Contains("taskkill /F");
        await Assert.That(cause).DoesNotContain("jetsam");
        await Assert.That(cause).DoesNotContain("kill -9");
        await Assert.That(advice).DoesNotContain("service install");
        await Assert.That(advice).Contains("supervisor");
    }

    [Test]
    public async Task An_unsupervised_macOS_daemon_keeps_the_jetsam_cause_and_the_install_advice() {
        var (cause, advice) = DaemonRunner.UncleanExitWording(OSPlatform.OSX, supervised: false);

        await Assert.That(cause).Contains("jetsam");
        await Assert.That(advice).Contains("kcap daemon service install");
    }

    [Test]
    public async Task A_Linux_daemon_names_the_OOM_killer_not_jetsam() {
        var (cause, _) = DaemonRunner.UncleanExitWording(OSPlatform.Linux, supervised: false);

        await Assert.That(cause).Contains("OOM killer");
        await Assert.That(cause).DoesNotContain("jetsam");
    }

    [Test]
    public async Task An_unsupervised_Windows_daemon_is_advised_to_install_the_service() {
        var (_, advice) = DaemonRunner.UncleanExitWording(OSPlatform.Windows, supervised: false);

        await Assert.That(advice).Contains("kcap daemon service install");
    }
}
