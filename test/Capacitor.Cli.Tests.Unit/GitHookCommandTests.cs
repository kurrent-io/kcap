using Capacitor.Cli.Recording;

namespace Capacitor.Cli.Tests.Unit;

/// <summary>The hook command run by a real git. The repository's own config includes the hook file, as the global
/// one does once kcap is installed, because the assembly pins the global config for every git it starts.</summary>
[ParallelLimiter<SubprocessLimit>]
public class GitHookCommandTests {
    [TempDir] public required TempDir Tmp { get; init; }

    GitRepo Repo => field ??= GitRepo.InitIn(Tmp.CreateDir("repo"));

    string HookFile => Tmp.PathTo("git-hook.gitconfig");

    static void SkipWithoutConfigHooks() =>
        Skip.When(GitHookInstaller.InstalledGitVersion() is not { } git || git < GitHookInstaller.MinimumGit, "config hooks need git 2.54+");

    string Command(string bin) => GitHookProbe.CommandFor(bin, HookFile);

    void Install(string bin) {
        Repo.Do("config", "--file", HookFile, "hook.kcap.command", Command(bin));
        Repo.Do("config", "--file", HookFile, "--add", "hook.kcap.event", "post-commit");
        Repo.Do("config", "--file", HookFile, "--add", "hook.kcap.event", "post-merge");
        Repo.Config("include.path", HookFile);
    }

    /// <summary>One cherry-pick runs the hook once per commit from the config it read at the start, so every run
    /// after the first finds the file already gone, and must be silent too; so must a later git, which reads an
    /// include whose file is missing.</summary>
    [Test]
    public async Task Commits_with_the_binary_gone_are_silent_and_delete_the_hook_file() {
        SkipWithoutConfigHooks();
        Repo.CreateFile("a.txt", "x");
        Repo.CommitAll("base");
        var main = Repo.CurrentBranch;
        Repo.Checkout("topic", create: true);
        foreach (var file in new[] { "b.txt", "c.txt", "d.txt" }) {
            Repo.CreateFile(file, file);
            Repo.CommitAll(file);
        }
        Repo.Checkout(main);
        var start = Repo.Head;
        Install(Tmp.PathTo("gone", "kcap"));

        var replay = Repo.Do("cherry-pick", $"{main}..topic");
        Repo.CreateFile("e.txt", "e");
        var later = Repo.CommitAll("later");

        await Assert.That(replay.StdErr).IsEmpty();
        await Assert.That(later.StdErr).IsEmpty();
        await Assert.That(Repo.Do("rev-list", "--count", $"{start}..HEAD").Text).IsEqualTo("4");
        await Assert.That(File.Exists(HookFile)).IsFalse();
    }

    /// <summary>git commit ignores the hook's exit status; git hook run reports it.</summary>
    [Test]
    public async Task A_hook_with_its_binary_gone_exits_zero() {
        SkipWithoutConfigHooks();
        Install(Tmp.PathTo("gone", "kcap"));

        var hook = Repo.Try("hook", "run", "post-commit");

        await Assert.That(hook.ExitCode).IsEqualTo(0);
        await Assert.That(hook.StdErr).IsEmpty();
        await Assert.That(File.Exists(HookFile)).IsFalse();
    }

    /// <summary>An upgrade that moves kcap rewrites the hook file while a git that started before it still runs the
    /// old command, which git's own command line stands in for here.</summary>
    [Test]
    public async Task A_hook_for_a_binary_gone_leaves_a_hook_file_repointed_since() {
        SkipWithoutConfigHooks();
        Install(Tmp.PathTo("new", "kcap"));

        var hook = Repo.Try("-c", $"hook.kcap.command={Command(Tmp.PathTo("gone", "kcap"))}", "hook", "run", "post-commit");

        await Assert.That(hook.ExitCode).IsEqualTo(0);
        await Assert.That(Repo.Do("config", "--file", HookFile, "--get", "hook.kcap.command").Text).IsEqualTo(Command(Tmp.PathTo("new", "kcap")));
    }

    /// <summary>A bare name is what the installer writes when kcap cannot find its own path, and exec looks it up on
    /// PATH. <c>true</c> stands in for a kcap found there.</summary>
    [Test]
    public async Task A_bare_binary_on_the_path_keeps_its_hook_file() {
        SkipWithoutConfigHooks();
        Install("true");

        Repo.CreateFile("a.txt", "x");
        var commit = Repo.CommitAll("first");

        await Assert.That(commit.StdErr).IsEmpty();
        await Assert.That(File.Exists(HookFile)).IsTrue();
    }

    /// <summary>git appends <c>"$@"</c> to a shell command, so post-merge's squash flag reaches kcap only when
    /// the command ends in the kcap invocation.</summary>
    [Test]
    public async Task A_hook_with_its_binary_present_runs_it_with_gits_arguments() {
        SkipWithoutConfigHooks();
        Skip.When(OperatingSystem.IsWindows(), "the stub binary is a POSIX shell script");
        var output = Tmp.PathTo("calls");
        var bin = Tmp.CreateExecutable("bin/kcap", $"#!/bin/sh\nprintf '%s\\n' \"$*\" >> '{output}'\n");
        Install(bin);

        Repo.CreateFile("a.txt", "x");
        Repo.CommitAll("base");
        var main = Repo.CurrentBranch;
        Repo.Checkout("topic", create: true);
        Repo.CreateFile("b.txt", "y");
        Repo.CommitAll("topic work");
        Repo.Checkout(main);
        Repo.Do("merge", "-q", "--no-ff", "--no-edit", "topic");

        await Assert.That(File.ReadAllText(output)).IsEqualTo("git-hook\ngit-hook\ngit-hook 0\n");
        await Assert.That(File.Exists(HookFile)).IsTrue();
    }
}
