using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Recording;
using TUnit.Core.Enums;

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

    void Config(params string[] arguments) => GitRepo.At(Home.Path).Do(["config", "--file", Home.PathTo(".gitconfig"), ..arguments]);

    // A git first on PATH that fails the calls matching a shell pattern the way a config lock another git holds does.
    EnvScope FailingGit(string pattern) {
        var git = BinaryProbe.FromEnvironment().Resolve("git")!;
        var bin = Home.CreateDir("bin");
        bin.CreateExecutable("git", $$"""
            #!/bin/sh
            case "$*" in {{pattern}}) echo "error: could not lock config file" >&2; exit 255;; esac
            exec '{{git}}' "$@"
            """);

        return EnvScope.Exclusive("PATH", $"{bin.Path}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}");
    }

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

    /// <summary>The include line is the user's opt-in, so a refresh after they take it out adds none. The file stays
    /// current all the same, because one naming an old binary holds an install the desktop app is taking over.</summary>
    [Test]
    public async Task A_refresh_adds_back_no_include_the_user_removed_and_keeps_the_file_current() {
        Installer.Install();
        GitRepo.At(Home.Path).Do("config", "--file", Home.PathTo(".gitconfig"), "--unset", "include.path");
        File.WriteAllText(HookFile, "[hook \"kcap\"]\n\tcommand = \"'/old/kcap' git-hook\"\n\tevent = post-commit\n");

        await Assert.That(Installer.Refresh()).IsTrue();

        await Assert.That(Entry("include.path")).IsNull();
        await Assert.That(Hook("hook.kcap.command")).IsEqualTo(Command);
    }

    /// <summary>The desktop app refreshes with a PATH that may hold no git; that says nothing about the install.</summary>
    [Test, NotInParallel]
    public async Task A_refresh_with_no_git_to_run_changes_nothing() {
        Installer.Install();
        var empty = Home.CreateDir("empty-path").Path;

        using (EnvScope.Exclusive("PATH", empty))
            await Assert.That(Installer.Refresh()).IsTrue();

        await Assert.That(Hook("hook.kcap.command")).IsEqualTo(Command);
    }

    [Test]
    public async Task A_refresh_that_cannot_read_the_git_config_fails() {
        Installer.Install();
        File.AppendAllText(Home.PathTo(".gitconfig"), "[hook ");

        await Assert.That(Installer.Refresh()).IsFalse();
        await Assert.That(File.Exists(HookFile)).IsTrue();
    }

    /// <summary>git reads the XDG file as well as ~/.gitconfig, so an install there still counts once the user
    /// creates ~/.gitconfig.</summary>
    [Test]
    public async Task A_refresh_and_a_remove_find_an_include_in_the_xdg_config_beside_a_gitconfig() {
        Home.CreateFile([".config", "git", "config"], "[user]\n\tname = t\n");
        Installer.Install();
        Home.CreateFile(".gitconfig", "[user]\n\temail = t@t\n");
        File.Delete(HookFile);

        await Assert.That(Installer.Refresh()).IsTrue();
        await Assert.That(Hook("hook.kcap.command")).IsEqualTo(Command);

        await Assert.That(Installer.Remove()).IsTrue();
        await Assert.That(Entry("include.path", Path.Combine(".config", "git", "config"))).IsNull();
    }

    /// <summary>With the include there, hook keys in the git config are the user's own: an extra event, or a
    /// command of theirs, even one shaped like the command older kcap wrote.</summary>
    [Test]
    [Arguments("/usr/local/bin/my-kcap-wrapper")]
    [Arguments("'/usr/local/bin/my-kcap-wrapper' git-hook")]
    public async Task A_refresh_keeps_the_users_own_hook_keys_beside_the_include(string command) {
        Installer.Install();
        GitRepo.At(Home.Path).Do("config", "--file", Home.PathTo(".gitconfig"), "--add", "hook.kcap.event", "pre-push");
        GitRepo.At(Home.Path).Do("config", "--file", Home.PathTo(".gitconfig"), "hook.kcap.command", command);

        await Assert.That(Installer.Refresh()).IsTrue();

        await Assert.That(Entry("hook.kcap.event")).IsEqualTo("pre-push");
        await Assert.That(Entry("hook.kcap.command")).IsEqualTo(command);
    }

    /// <summary>An event the user added leans on kcap's command, so taking that away must take the event too.</summary>
    [Test]
    public async Task Remove_leaves_no_event_without_a_command() {
        Installer.Install();
        GitRepo.At(Home.Path).Do("config", "--file", Home.PathTo(".gitconfig"), "--add", "hook.kcap.event", "pre-push");

        await Assert.That(Installer.Remove()).IsTrue();

        await Assert.That(Entry("hook.kcap.event")).IsNull();
    }

    /// <summary>A newline is legal in a Unix path, and a bare one in the included file stops git reading any config.</summary>
    [Test]
    public async Task A_newline_in_the_binary_path_comes_back_as_the_command() {
        var installer = new GitHookInstaller(Home.Home, () => "/opt/new\nline/kcap", gitTimeout: TimeSpan.FromMinutes(1));

        await Assert.That(installer.Install()).IsTrue();

        await Assert.That(Hook("hook.kcap.command")).IsEqualTo(GitHookProbe.CommandFor("/opt/new\nline/kcap", HookFile));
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

    /// <summary>The hook file is kcap's own, and a refresh writes it even when nothing includes it, so a link at its
    /// path is replaced rather than written through to whatever it names.</summary>
    [Test, ExcludeOn(OS.Windows)]
    public async Task An_install_replaces_a_link_at_the_hook_path_instead_of_writing_through_it() {
        var target = Home.CreateFile("elsewhere", "keep");
        Home.CreateDir(".config", "kcap");
        File.CreateSymbolicLink(HookFile, target);

        await Assert.That(Installer.Install()).IsTrue();

        await Assert.That(File.ReadAllText(target)).IsEqualTo("keep");
        await Assert.That(new FileInfo(HookFile).LinkTarget).IsNull();
        await Assert.That(Hook("hook.kcap.command")).IsEqualTo(Command);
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

    /// <summary>A config lock another git holds can fail the events' removal, and the read that checks it can fail
    /// too; the command must stay until they are known gone, or git refuses every add and commit.</summary>
    [Test, NotInParallel, ExcludeOn(OS.Windows)]
    public async Task An_older_entry_whose_events_cannot_be_removed_keeps_its_command() {
        Home.CreateFile(".gitconfig", "[hook \"kcap\"]\n\tcommand = '/old/kcap' git-hook\n\tevent = post-commit\n");

        using (FailingGit("""*"--unset-all hook.kcap.event"*|*"--get-all hook.kcap.event"*"""))
            await Assert.That(Installer.Remove()).IsFalse();

        await Assert.That(Entry("hook.kcap.command")).IsEqualTo("'/old/kcap' git-hook");
        await Assert.That(Entry("hook.kcap.event")).IsEqualTo("post-commit");
    }

    /// <summary>The events go before the include that supplies their command, so an uninstall that stops between
    /// the two leaves git a valid config.</summary>
    [Test, NotInParallel, ExcludeOn(OS.Windows)]
    public async Task Remove_keeps_the_include_while_events_still_lean_on_it() {
        Installer.Install();
        Config("--add", "hook.kcap.event", "pre-push");

        using (FailingGit("""*"--unset-all hook.kcap.event"*"""))
            await Assert.That(Installer.Remove()).IsFalse();

        await Assert.That(Entry("include.path")).IsEqualTo(HookFile);
    }

    /// <summary>An include git could not be asked about may still be there, and the next refresh would act on it.</summary>
    [Test, NotInParallel, ExcludeOn(OS.Windows)]
    public async Task Remove_fails_when_git_cannot_say_whether_the_config_includes_the_hook() {
        Installer.Install();

        using (FailingGit("""*"--get-all include.path"*"""))
            await Assert.That(Installer.Remove()).IsFalse();

        await Assert.That(Entry("include.path")).IsEqualTo(HookFile);
    }

    /// <summary>A command of the user's own in the other global file is what their event runs.</summary>
    [Test]
    public async Task Remove_keeps_events_a_command_in_the_other_global_file_runs() {
        Home.CreateFile([".config", "git", "config"], "[hook \"kcap\"]\n\tcommand = /usr/local/bin/my-kcap-wrapper\n");
        Home.CreateFile(".gitconfig", "[hook \"kcap\"]\n\tevent = pre-push\n");

        await Assert.That(Installer.Remove()).IsTrue();

        await Assert.That(Entry("hook.kcap.event")).IsEqualTo("pre-push");
    }

    /// <summary>Older kcap wrote one command value; another in the same file is the user's.</summary>
    [Test]
    public async Task Moving_an_older_entry_keeps_another_command_value_in_its_file() {
        Home.CreateFile(".gitconfig", "[hook \"kcap\"]\n\tcommand = /usr/local/bin/my-kcap-wrapper\n\tcommand = '/old/kcap' git-hook\n\tevent = post-commit\n");

        await Assert.That(Installer.Refresh()).IsTrue();

        await Assert.That(Entry("hook.kcap.command")).IsEqualTo("/usr/local/bin/my-kcap-wrapper");
    }

    /// <summary>The hook file is kcap's own, so a refresh with no git still repoints it; one naming an old binary
    /// holds an install the desktop app is taking over.</summary>
    [Test, NotInParallel]
    public async Task A_refresh_with_no_git_to_run_still_repoints_the_hook_file() {
        Installer.Install();
        File.WriteAllText(HookFile, "[hook \"kcap\"]\n\tcommand = \"'/old/kcap' git-hook\"\n\tevent = post-commit\n");
        var empty = Home.CreateDir("empty-path").Path;

        using (EnvScope.Exclusive("PATH", empty))
            await Assert.That(Installer.Refresh()).IsTrue();

        await Assert.That(Hook("hook.kcap.command")).IsEqualTo(Command);
    }
}
