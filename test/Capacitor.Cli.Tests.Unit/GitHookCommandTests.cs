using Capacitor.Cli.Recording;

namespace Capacitor.Cli.Tests.Unit;

/// <summary>The hook command run by a real git. The entry goes in the repository's own config, because the
/// assembly pins the global one for every git it starts.</summary>
[ParallelLimiter<SubprocessLimit>]
public class GitHookCommandTests {
    [TempDir] public required TempDir Tmp { get; init; }

    GitRepo Repo => field ??= GitRepo.InitIn(Tmp.CreateDir("repo"));

    static void SkipWithoutConfigHooks() =>
        Skip.When(GitHookInstaller.InstalledGitVersion() is not { } git || git < GitHookInstaller.MinimumGit, "config hooks need git 2.54+");

    void Install(string bin, string marker) {
        Repo.Config("hook.kcap.command", GitHookProbe.CommandFor(bin, Repo.PathTo(".git", "config"), marker));
        Repo.Do("config", "--add", "hook.kcap.event", "post-commit");
        Repo.Do("config", "--add", "hook.kcap.event", "post-merge");
    }

    bool HasEntry() => Repo.Try("config", "--get-regexp", @"^hook\.kcap\.").ExitCode == 0;

    /// <summary>A rebase replays several commits; the runs that find the section already gone must be silent too.</summary>
    [Test]
    public async Task A_commit_with_the_binary_gone_is_silent_removes_the_entry_and_leaves_the_marker() {
        SkipWithoutConfigHooks();
        var marker = Tmp.PathTo("marker");
        Install(Tmp.PathTo("gone", "kcap"), marker);

        Repo.CreateFile("a.txt", "x");
        var first = Repo.CommitAll("first");
        Repo.CreateFile("b.txt", "y");
        var second = Repo.CommitAll("second");

        await Assert.That(first.StdErr).IsEmpty();
        await Assert.That(second.StdErr).IsEmpty();
        await Assert.That(HasEntry()).IsFalse();
        await Assert.That(File.Exists(marker)).IsTrue();
    }

    [Test]
    public async Task A_missing_marker_folder_still_removes_the_entry_silently() {
        SkipWithoutConfigHooks();
        var marker = Tmp.PathTo("no-such-dir", "marker");
        Install(Tmp.PathTo("gone", "kcap"), marker);

        Repo.CreateFile("a.txt", "x");
        var commit = Repo.CommitAll("first");

        await Assert.That(commit.StdErr).IsEmpty();
        await Assert.That(HasEntry()).IsFalse();
        await Assert.That(File.Exists(marker)).IsFalse();
    }

    /// <summary>git appends <c>"$@"</c> to a shell command, so post-merge's squash flag reaches kcap only when
    /// the command ends in the kcap invocation.</summary>
    [Test]
    public async Task A_hook_with_its_binary_present_runs_it_with_gits_arguments() {
        SkipWithoutConfigHooks();
        Skip.When(OperatingSystem.IsWindows(), "the stub binary is a POSIX shell script");
        var output = Tmp.PathTo("calls");
        var marker = Tmp.PathTo("marker");
        var bin = Tmp.CreateExecutable("bin/kcap", $"#!/bin/sh\nprintf '%s\\n' \"$*\" >> '{output}'\n");
        Install(bin, marker);

        Repo.CreateFile("a.txt", "x");
        Repo.CommitAll("base");
        var main = Repo.CurrentBranch;
        Repo.Checkout("topic", create: true);
        Repo.CreateFile("b.txt", "y");
        Repo.CommitAll("topic work");
        Repo.Checkout(main);
        Repo.Do("merge", "-q", "--no-ff", "--no-edit", "topic");

        await Assert.That(File.ReadAllText(output)).IsEqualTo("git-hook\ngit-hook\ngit-hook 0\n");
        await Assert.That(HasEntry()).IsTrue();
        await Assert.That(File.Exists(marker)).IsFalse();
    }
}
