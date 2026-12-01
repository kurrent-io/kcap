using Capacitor.Cli.Recording;

namespace Capacitor.Cli.Tests.Unit;

[ParallelLimiter<SubprocessLimit>]
public class GitHookInstallerTests {
    const string Binary = "/opt/kcap's/kcap";

    [TempHome] public required TempHome Home { get; init; }

    string HookFile => Home.PathTo(".config", "kcap", "git-hook.gitconfig");

    string Command => GitHookProbe.CommandFor(Binary, HookFile);

    // The production cap is shorter than a loaded Windows runner can take to start git.
    GitHookInstaller Installer => field ??= new(Home.Home, () => Binary, gitTimeout: TimeSpan.FromMinutes(1));

    string? Entry(string key, string file = ".gitconfig") {
        var git = GitRepo.At(Home.Path).Try("config", "--file", Path.Combine(Home.Path, file), "--get-all", key);

        return git.ExitCode == 0 ? git.Text : null;
    }

    string? Hook(string key) => Entry(key, HookFile);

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

    /// <summary>git reads the file kcap writes itself, so its quoting has to come out as the command.</summary>
    [Test]
    public async Task An_install_writes_the_hook_file_and_includes_it_from_the_git_config() {
        Home.CreateFile(".gitconfig", "[user]\n\tname = t\n");

        await Assert.That(Installer.Install()).IsTrue();

        await Assert.That(Hook("hook.kcap.command")).IsEqualTo(Command);
        await Assert.That(Hook("hook.kcap.event")).IsEqualTo("post-commit\npost-merge");
        await Assert.That(Entry("include.path")).IsEqualTo(HookFile);
        await Assert.That(Entry("hook.kcap.command")).IsNull();
        await Assert.That(Entry("user.name")).IsEqualTo("t");
    }

    [Test]
    public async Task A_refresh_adds_no_hook_the_git_config_does_not_include() {
        await Assert.That(Installer.Refresh()).IsTrue();

        await Assert.That(File.Exists(HookFile)).IsFalse();
        await Assert.That(Entry("include.path")).IsNull();
    }

    /// <summary>The hook deletes its file once kcap's binary is gone, which an upgrade swapping it looks like too.</summary>
    [Test]
    public async Task A_refresh_puts_back_a_hook_file_the_hook_deleted() {
        Installer.Install();
        File.Delete(HookFile);

        await Assert.That(Installer.Refresh()).IsTrue();

        await Assert.That(Hook("hook.kcap.command")).IsEqualTo(Command);
        await Assert.That(Hook("hook.kcap.event")).IsEqualTo("post-commit\npost-merge");
    }

    [Test]
    public async Task A_refresh_repoints_a_hook_file_at_another_binary() {
        Installer.Install();
        File.WriteAllText(HookFile, "[hook \"kcap\"]\n\tcommand = \"'/old/kcap' git-hook\"\n\tevent = post-commit\n");

        await Assert.That(Installer.Refresh()).IsTrue();

        await Assert.That(Hook("hook.kcap.command")).IsEqualTo(Command);
        await Assert.That(Hook("hook.kcap.event")).IsEqualTo("post-commit\npost-merge");
    }

    /// <summary>The include line is the user's opt-in, so a refresh after they take it out puts nothing back.</summary>
    [Test]
    public async Task A_refresh_leaves_out_a_hook_the_user_removed_from_the_git_config() {
        Installer.Install();
        GitRepo.At(Home.Path).Do("config", "--file", Home.PathTo(".gitconfig"), "--unset", "include.path");
        File.Delete(HookFile);

        await Assert.That(Installer.Refresh()).IsTrue();

        await Assert.That(File.Exists(HookFile)).IsFalse();
        await Assert.That(Entry("include.path")).IsNull();
    }

    /// <summary>An entry older kcap wrote into the git config itself moves into the hook file, and the user's off
    /// switch stays where they set it.</summary>
    [Test]
    public async Task A_refresh_moves_an_entry_in_the_git_config_into_the_hook_file() {
        Home.CreateFile(".gitconfig", "[hook \"kcap\"]\n\tcommand = '/old/kcap' git-hook\n\tevent = post-commit\n\tevent = post-rewrite\n\tenabled = false\n");

        await Assert.That(Installer.Refresh()).IsTrue();

        await Assert.That(Hook("hook.kcap.command")).IsEqualTo(Command);
        await Assert.That(Entry("include.path")).IsEqualTo(HookFile);
        await Assert.That(Entry("hook.kcap.command")).IsNull();
        await Assert.That(Entry("hook.kcap.event")).IsNull();
        await Assert.That(Entry("hook.kcap.enabled")).IsEqualTo("false");
    }

    [Test]
    public async Task An_install_into_a_git_config_git_cannot_read_fails() {
        Home.CreateFile(".gitconfig", "[hook ");

        await Assert.That(Installer.Install()).IsFalse();
    }

    [Test]
    public async Task An_install_writes_the_xdg_config_when_only_that_exists() {
        Home.CreateFile([".config", "git", "config"], "[user]\n\tname = t\n");

        Installer.Install();

        await Assert.That(Entry("include.path", Path.Combine(".config", "git", "config"))).IsEqualTo(HookFile);
        await Assert.That(File.Exists(Home.PathTo(".gitconfig"))).IsFalse();
    }

    [Test]
    public async Task Remove_takes_the_include_and_the_hook_file_out_and_leaves_the_rest() {
        Home.CreateFile(".gitconfig", "[user]\n\tname = t\n[include]\n\tpath = ~/.gitconfig.local\n");
        Installer.Install();

        await Assert.That(Installer.Remove()).IsTrue();

        await Assert.That(Entry("include.path")).IsEqualTo("~/.gitconfig.local");
        await Assert.That(Entry("user.name")).IsEqualTo("t");
        await Assert.That(File.Exists(HookFile)).IsFalse();
        await Assert.That(Installer.IsInstalled()).IsFalse();
    }

    [Test]
    public async Task Remove_takes_out_an_entry_older_kcap_wrote_into_the_git_config() {
        Home.CreateFile(".gitconfig", "[hook \"kcap\"]\n\tcommand = '/old/kcap' git-hook\n\tevent = post-commit\n");

        await Assert.That(Installer.Remove()).IsTrue();

        await Assert.That(Entry("hook.kcap.command")).IsNull();
        await Assert.That(Entry("hook.kcap.event")).IsNull();
    }

    /// <summary>With no git to run, no git reads the entry either, so uninstall must not stay incomplete
    /// over it — while a working git that cannot read the config still fails.</summary>
    [Test, NotInParallel]
    public async Task Remove_succeeds_when_no_git_can_run() {
        Home.CreateFile(".gitconfig", "[hook ");
        Home.CreateFile([".config", "kcap", "git-hook.gitconfig"], "[hook \"kcap\"]\n");
        var empty = Home.CreateDir("empty-path").Path;

        using (EnvScope.Exclusive("PATH", empty))
            await Assert.That(Installer.Remove()).IsTrue();

        await Assert.That(File.Exists(HookFile)).IsFalse();
        await Assert.That(Installer.Remove()).IsFalse();
    }
}
