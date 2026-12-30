using Capacitor.Cli.Core;
using Capacitor.App.Platform;
using Capacitor.App.Platform.Linux;

namespace Capacitor.App.Tests.Unit.Platform.Linux;

public class AppImageInstallTests {
    [TempDir] public required TempDir Tmp { get; init; }

    string TakeCliOutOfMount(string image = "/apps/Kcap.AppImage", string build = "1.4.0") =>
        new AppImageInstall(image).TakeCliOutOfMount(_ => null, new UserHome(Tmp.PathTo("home")), Tmp.PathTo("mount"), out _, build);

    /// A daemon already on the copy stays on it, so the failure names that copy for the report on such a daemon.
    [Test]
    public async Task A_cli_that_cannot_be_copied_out_runs_from_the_mount_and_the_failure_names_the_copy() {
        Tmp.CreateFile("mount/bin/kcap-daemon", "daemon v2");
        Tmp.CreateFile("home/.local/share/kcap/desktop/bin", "a file where the copy's directory goes");

        var cli = new AppImageInstall("/apps/Kcap.AppImage")
            .TakeCliOutOfMount(_ => null, new UserHome(Tmp.PathTo("home")), Tmp.PathTo("mount"), out var failure, "1.4.0");

        await Assert.That(cli).IsEqualTo(Tmp.PathTo("mount", "bin"));
        await Assert.That(failure!.Directory).IsEqualTo(Tmp.PathTo("home", ".local", "share", "kcap", "desktop", "bin"));
        await Assert.That(failure.Reason).IsNotEmpty();
        await Assert.That(failure.DaemonCopied).IsFalse();
    }

    /// A daemon binary replaced before a later file failed restarts into the new version, so the failure says it was copied.
    [Test]
    public async Task A_failure_after_the_daemon_binary_was_copied_says_so() {
        Tmp.CreateFile("mount/bin/kcap", "cli v2");
        Tmp.CreateFile("mount/bin/kcap-daemon", "daemon v2");
        Tmp.CreateFile("mount/bin/libpty_shim.so", "shim v2");
        Tmp.CreateFile("home/.local/share/kcap/desktop/bin/kcap-daemon", "daemon v1");
        Tmp.CreateDir("home/.local/share/kcap/desktop/bin/libpty_shim.so");

        new AppImageInstall("/apps/Kcap.AppImage")
            .TakeCliOutOfMount(_ => null, new UserHome(Tmp.PathTo("home")), Tmp.PathTo("mount"), out var failure, "1.4.0");

        await Assert.That(File.ReadAllText(Tmp.PathTo("home", ".local", "share", "kcap", "desktop", "bin", "kcap-daemon"))).IsEqualTo("daemon v2");
        await Assert.That(failure!.DaemonCopied).IsTrue();
    }

    [Test]
    public async Task Neither_binary_is_replaced_when_the_engine_they_load_cannot_be_copied() {
        Tmp.CreateFile("mount/bin/kcap", "cli v2");
        Tmp.CreateFile("mount/bin/kcap-daemon", "daemon v2");
        Tmp.CreateFile("mount/bin/libe_sqlite3.so", "engine v2");
        var cli    = Tmp.CreateFile("home/.local/share/kcap/desktop/bin/kcap", "cli v1");
        var daemon = Tmp.CreateFile("home/.local/share/kcap/desktop/bin/kcap-daemon", "daemon v1");
        Tmp.CreateDir("home/.local/share/kcap/desktop/bin/libe_sqlite3.so");

        new AppImageInstall("/apps/Kcap.AppImage")
            .TakeCliOutOfMount(_ => null, new UserHome(Tmp.PathTo("home")), Tmp.PathTo("mount"), out var failure, "1.4.0");

        await Assert.That(File.ReadAllText(cli)).IsEqualTo("cli v1");
        await Assert.That(File.ReadAllText(daemon)).IsEqualTo("daemon v1");
        await Assert.That(failure!.DaemonCopied).IsFalse();
    }

    [Test]
    public async Task The_cli_runs_from_bin_when_the_bundle_has_one_and_beside_the_app_otherwise() {
        Tmp.CreateFile("linux/bin/kcap", "cli");
        Tmp.CreateFile("mac/kcap", "cli");

        await Assert.That(BundleLayout.CliDirectory(Tmp.PathTo("linux"))).IsEqualTo(Tmp.PathTo("linux", "bin"));
        await Assert.That(BundleLayout.CliDirectory(Tmp.PathTo("mac"))).IsEqualTo(Tmp.PathTo("mac"));
    }

    [Test]
    public async Task The_cli_and_plugin_are_copied_out_of_the_mount_and_refreshed_when_they_change() {
        Tmp.CreateFile("mount/bin/kcap", "cli v1");
        Tmp.CreateFile("mount/bin/kcap-daemon", "daemon v1");
        Tmp.CreateFile("mount/bin/libe_sqlite3.so", "engine v1");
        Tmp.CreateFile("mount/kcap/.claude-plugin/plugin.json", "v1");
        Tmp.CreateFile("mount/kcap/hooks/old.json", "old");
        var staged = Tmp.PathTo("home", ".local", "share", "kcap", "desktop", "bin");
        var plugin = Tmp.PathTo("home", ".local", "share", "kcap", "desktop", "kcap");

        await Assert.That(TakeCliOutOfMount()).IsEqualTo(staged);
        await Assert.That(File.ReadAllText(Path.Combine(staged, "kcap-daemon"))).IsEqualTo("daemon v1");
        await Assert.That(File.ReadAllText(Path.Combine(staged, "libe_sqlite3.so"))).IsEqualTo("engine v1");
        await Assert.That(File.Exists(Path.Combine(staged, "libpty_shim.so"))).IsFalse();
        await Assert.That(File.ReadAllText(Path.Combine(plugin, ".claude-plugin", "plugin.json"))).IsEqualTo("v1");

        File.WriteAllText(Tmp.PathTo("mount", "bin", "kcap-daemon"), "daemon v2");
        File.WriteAllText(Tmp.PathTo("mount", "kcap", ".claude-plugin", "plugin.json"), "v2");
        File.Delete(Tmp.PathTo("mount", "kcap", "hooks", "old.json"));
        TakeCliOutOfMount();

        await Assert.That(File.ReadAllText(Path.Combine(staged, "kcap-daemon"))).IsEqualTo("daemon v2");
        await Assert.That(Directory.GetFiles(staged).Length).IsEqualTo(3);
        await Assert.That(File.ReadAllText(Path.Combine(plugin, ".claude-plugin", "plugin.json"))).IsEqualTo("v2");
        await Assert.That(File.Exists(Path.Combine(plugin, "hooks", "old.json"))).IsFalse();
        await Assert.That(Directory.GetDirectories(Path.GetDirectoryName(plugin)!).Length).IsEqualTo(2);
    }

    [Test]
    public async Task An_unchanged_image_skips_the_bundle_comparison_and_a_changed_one_restages() {
        var image = Tmp.CreateFile("Kcap.AppImage", "image v1");
        Tmp.CreateFile("mount/bin/kcap", "cli v1");
        Tmp.CreateFile("mount/bin/kcap-daemon", "daemon v1");
        Tmp.CreateFile("mount/kcap/.claude-plugin/plugin.json", "v1");
        var plugin = Tmp.PathTo("home", ".local", "share", "kcap", "desktop", "kcap");
        var staged = Path.Combine(TakeCliOutOfMount(image), "kcap-daemon");

        File.WriteAllText(Tmp.PathTo("mount", "bin", "kcap-daemon"), "daemon v2");
        TakeCliOutOfMount(image);
        await Assert.That(File.ReadAllText(staged)).IsEqualTo("daemon v1");

        File.Delete(staged);
        TakeCliOutOfMount(image);
        await Assert.That(File.ReadAllText(staged)).IsEqualTo("daemon v2");

        Directory.Delete(plugin, recursive: true);
        TakeCliOutOfMount(image);
        await Assert.That(File.Exists(Path.Combine(plugin, ".claude-plugin", "plugin.json"))).IsTrue();

        File.WriteAllText(Tmp.PathTo("mount", "bin", "kcap-daemon"), "daemon v3");
        File.WriteAllText(image, "image v2 is longer");
        TakeCliOutOfMount(image);
        await Assert.That(File.ReadAllText(staged)).IsEqualTo("daemon v3");
    }

    /// A copy started from the old image while the updater replaces it sees the new file at the path; its stamp
    /// must not let the new version's own launch skip staging the new CLI.
    [Test]
    public async Task A_copy_running_the_old_image_does_not_vouch_for_the_new_one_at_its_path() {
        var image = Tmp.CreateFile("Kcap.AppImage", "image v2 already at the path");
        Tmp.CreateFile("mount/bin/kcap", "cli v1");
        Tmp.CreateFile("mount/bin/kcap-daemon", "daemon v1");
        var staged = Path.Combine(TakeCliOutOfMount(image), "kcap-daemon");

        File.WriteAllText(Tmp.PathTo("mount", "bin", "kcap"), "cli v2 is a different size");
        File.WriteAllText(Tmp.PathTo("mount", "bin", "kcap-daemon"), "daemon v2 is a different size");
        TakeCliOutOfMount(image);

        await Assert.That(File.ReadAllText(staged)).IsEqualTo("daemon v2 is a different size");
    }

    /// The old copy wrote the stamp for the path's new image; the new build's launch must restage even when its CLI
    /// matches the old one in size and only its plugin changed.
    [Test]
    public async Task A_new_build_restages_a_same_size_cli_and_a_changed_plugin() {
        var image = Tmp.CreateFile("Kcap.AppImage", "image v2 already at the path");
        Tmp.CreateFile("mount/bin/kcap", "cli v1");
        Tmp.CreateFile("mount/bin/kcap-daemon", "daemon v1");
        Tmp.CreateFile("mount/kcap/.claude-plugin/plugin.json", "plugin v1");
        var staged = Path.Combine(TakeCliOutOfMount(image, build: "1.4.0"), "kcap-daemon");
        var plugin = Tmp.PathTo("home", ".local", "share", "kcap", "desktop", "kcap", ".claude-plugin", "plugin.json");

        File.WriteAllText(Tmp.PathTo("mount", "bin", "kcap-daemon"), "daemon v2");
        File.WriteAllText(Tmp.PathTo("mount", "kcap", ".claude-plugin", "plugin.json"), "plugin v2");
        TakeCliOutOfMount(image, build: "1.4.1");

        await Assert.That(File.ReadAllText(staged)).IsEqualTo("daemon v2");
        await Assert.That(File.ReadAllText(plugin)).IsEqualTo("plugin v2");
    }
}
