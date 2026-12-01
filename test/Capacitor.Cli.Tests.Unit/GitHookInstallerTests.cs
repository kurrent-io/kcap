using Capacitor.Cli.Recording;

namespace Capacitor.Cli.Tests.Unit;

[ParallelLimiter<SubprocessLimit>]
public class GitHookInstallerTests {
    [TempHome] public required TempHome Home { get; init; }

    string Command(string config = ".gitconfig") =>
        GitHookProbe.CommandFor("/opt/kcap's/kcap", Path.Combine(Home.Path, config), Installer.RemovedMarkerPath);

    // The production cap is shorter than a loaded Windows runner can take to start git.
    GitHookInstaller Installer => field ??= new(Home.Home, () => "/opt/kcap's/kcap", gitTimeout: TimeSpan.FromMinutes(1));

    string? Entry(string key, string file = ".gitconfig") {
        var git = GitRepo.At(Home.Path).Try("config", "--file", Path.Combine(Home.Path, file), "--get-all", key);

        return git.ExitCode == 0 ? git.Text : null;
    }

    string Marker() => Home.CreateFile([".config", "kcap", "git-hook-removed"]);

    /// <summary>The vendor suffixes Apple and Git for Windows append must not hide the version setup
    /// compares against the config-hook minimum.</summary>
    [Test]
    [Arguments("git version 2.50.1 (Apple Git-155)", "2.50.1")]
    [Arguments("git version 2.54.0.windows.1", "2.54.0")]
    [Arguments("git version 2.54.0", "2.54.0")]
    [Arguments("git version 3.0", "3.0.0")]
    public async Task ParseGitVersion_reads_vendor_builds(string output, string expected) {
        await Assert.That(GitHookInstaller.ParseGitVersion(output)).IsEqualTo(Version.Parse(expected));
    }

    [Test]
    [Arguments("")]
    [Arguments("git: command not found")]
    [Arguments("git version unknown")]
    [Arguments("git version -1.54")]
    [Arguments("git version 2.-1")]
    public async Task ParseGitVersion_returns_null_for_output_it_cannot_read(string output) {
        await Assert.That(GitHookInstaller.ParseGitVersion(output)).IsNull();
    }

    /// <summary>Setup lists the git config as changed only on a write, so an install that finds the entry
    /// current must say it changed nothing.</summary>
    [Test]
    public async Task An_install_reports_a_change_only_when_it_writes() {
        await Assert.That(Installer.Install(out var first)).IsTrue();
        await Assert.That(first).IsTrue();

        await Assert.That(Installer.Install(out var second)).IsTrue();
        await Assert.That(second).IsFalse();
    }

    [Test]
    public async Task A_refresh_adds_no_entry_and_an_install_adds_one_for_every_event() {
        await Assert.That(Installer.Refresh()).IsTrue();
        await Assert.That(Entry("hook.kcap.command")).IsNull();

        await Assert.That(Installer.Install()).IsTrue();
        await Assert.That(Entry("hook.kcap.command")).IsEqualTo(Command());
        await Assert.That(Entry("hook.kcap.event")).IsEqualTo("post-commit\npost-merge");

        await Assert.That(Installer.Refresh()).IsTrue();
        await Assert.That(Entry("hook.kcap.event")).IsEqualTo("post-commit\npost-merge");
    }

    [Test]
    public async Task A_refresh_repoints_an_entry_at_another_binary() {
        Home.CreateFile(".gitconfig", "[hook \"kcap\"]\n\tcommand = '/old/kcap' git-hook\n\tevent = post-commit\n\tevent = post-rewrite\n\tenabled = false\n");

        await Assert.That(Installer.Refresh()).IsTrue();

        await Assert.That(Entry("hook.kcap.command")).IsEqualTo(Command());
        await Assert.That(Entry("hook.kcap.event")).IsEqualTo("post-commit\npost-merge");
        await Assert.That(Entry("hook.kcap.enabled")).IsEqualTo("false");
    }

    [Test]
    public async Task A_refresh_puts_back_an_entry_its_hook_removed() {
        var marker = Marker();

        await Assert.That(Installer.Refresh()).IsTrue();

        await Assert.That(Entry("hook.kcap.command")).IsEqualTo(Command());
        await Assert.That(Entry("hook.kcap.event")).IsEqualTo("post-commit\npost-merge");
        await Assert.That(File.Exists(marker)).IsFalse();
    }

    [Test]
    public async Task A_refresh_keeps_a_disabled_hook_disabled_when_it_puts_it_back() {
        Home.CreateFile(".gitconfig", "[hook \"kcap\"]\n\tenabled = false\n");
        Marker();

        Installer.Refresh();

        await Assert.That(Entry("hook.kcap.command")).IsEqualTo(Command());
        await Assert.That(Entry("hook.kcap.enabled")).IsEqualTo("false");
    }

    /// <summary>The marker is what the next refresh retries from.</summary>
    [Test]
    public async Task A_refresh_that_cannot_write_keeps_the_marker() {
        Home.CreateFile(".gitconfig", "[hook ");
        var marker = Marker();

        await Assert.That(Installer.Refresh()).IsFalse();
        await Assert.That(File.Exists(marker)).IsTrue();
    }

    [Test]
    public async Task Install_and_remove_forget_a_removal() {
        var marker = Marker();
        Installer.Install();
        await Assert.That(File.Exists(marker)).IsFalse();

        Marker();
        Installer.Remove();
        await Assert.That(File.Exists(marker)).IsFalse();
    }

    [Test]
    public async Task An_install_writes_the_xdg_config_when_only_that_exists() {
        Home.CreateFile([".config", "git", "config"], "[user]\n\tname = t\n");

        Installer.Install();

        await Assert.That(Entry("hook.kcap.command", ".config/git/config")).IsEqualTo(Command(Path.Combine(".config", "git", "config")));
        await Assert.That(File.Exists(Path.Combine(Home.Path, ".gitconfig"))).IsFalse();
    }

    [Test]
    public async Task Remove_takes_the_entry_out_and_leaves_the_rest() {
        Home.CreateFile(".gitconfig", "[user]\n\tname = t\n");
        Installer.Install();

        Installer.Remove();

        await Assert.That(Entry("hook.kcap.command")).IsNull();
        await Assert.That(Entry("user.name")).IsEqualTo("t");
    }

    /// <summary>With no git to run, no git reads the entry either, so uninstall must not stay incomplete
    /// over it — while a working git that cannot read the config still fails.</summary>
    [Test, NotInParallel]
    public async Task Remove_succeeds_when_no_git_can_run() {
        Home.CreateFile(".gitconfig", "[hook ");
        var empty = Home.CreateDir("empty-path").Path;

        using (EnvScope.Exclusive("PATH", empty))
            await Assert.That(Installer.Remove()).IsTrue();

        await Assert.That(Installer.Remove()).IsFalse();
    }
}
