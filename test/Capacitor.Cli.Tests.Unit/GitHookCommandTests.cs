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

    string Command(string bin, string marker) => GitHookProbe.CommandFor(bin, Repo.PathTo(".git", "config"), marker);

    void Install(string bin, string marker) {
        Repo.Config("hook.kcap.command", Command(bin, marker));
        Repo.Do("config", "--add", "hook.kcap.event", "post-commit");
        Repo.Do("config", "--add", "hook.kcap.event", "post-merge");
    }

    bool HasEntry() => Repo.Try("config", "--get-regexp", @"^hook\.kcap\.").ExitCode == 0;

    // A git that read the config before it changed: the command comes from git's own command line, the rest from the file.
    GitResult RunStale(string command, params string[] config) =>
        Repo.Try(["-c", $"hook.kcap.command={command}", ..config, "hook", "run", "post-commit"]);

    /// <summary>One cherry-pick runs the hook once per commit from the config it read at the start, so every run
    /// after the first finds the section already gone, and must be silent too.</summary>
    [Test]
    public async Task Commits_replayed_with_the_binary_gone_are_silent_and_remove_the_entry() {
        SkipWithoutConfigHooks();
        var marker = Tmp.PathTo("marker");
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
        Install(Tmp.PathTo("gone", "kcap"), marker);

        var replay = Repo.Do("cherry-pick", $"{main}..topic");

        await Assert.That(replay.StdErr).IsEmpty();
        await Assert.That(Repo.Do("rev-list", "--count", $"{start}..HEAD").Text).IsEqualTo("3");
        await Assert.That(HasEntry()).IsFalse();
        await Assert.That(File.Exists(marker)).IsTrue();
    }

    /// <summary>git commit ignores the hook's exit status; git hook run reports it.</summary>
    [Test]
    public async Task A_missing_marker_folder_still_removes_the_entry_silently() {
        SkipWithoutConfigHooks();
        var marker = Tmp.PathTo("no-such-dir", "marker");
        Install(Tmp.PathTo("gone", "kcap"), marker);

        var hook = Repo.Try("hook", "run", "post-commit");

        await Assert.That(hook.ExitCode).IsEqualTo(0);
        await Assert.That(hook.StdErr).IsEmpty();
        await Assert.That(HasEntry()).IsFalse();
        await Assert.That(File.Exists(marker)).IsFalse();
    }

    /// <summary>An upgrade that moves kcap repoints the entry while a git that started before it still runs the old
    /// command.</summary>
    [Test]
    public async Task A_hook_for_a_binary_gone_leaves_an_entry_repointed_since() {
        SkipWithoutConfigHooks();
        var marker = Tmp.PathTo("marker");
        Install(Tmp.PathTo("new", "kcap"), marker);

        var hook = RunStale(Command(Tmp.PathTo("gone", "kcap"), marker));

        await Assert.That(hook.ExitCode).IsEqualTo(0);
        await Assert.That(Repo.Do("config", "--get", "hook.kcap.command").Text).IsEqualTo(Command(Tmp.PathTo("new", "kcap"), marker));
        await Assert.That(File.Exists(marker)).IsFalse();
    }

    /// <summary>A refresh puts back a removed hook when it finds the marker, so a section deleted by hand must leave
    /// none.</summary>
    [Test]
    public async Task A_hook_that_finds_its_section_gone_leaves_no_marker() {
        SkipWithoutConfigHooks();
        var marker = Tmp.PathTo("marker");

        var hook = RunStale(Command(Tmp.PathTo("gone", "kcap"), marker), "-c", "hook.kcap.event=post-commit");

        await Assert.That(hook.ExitCode).IsEqualTo(0);
        await Assert.That(hook.StdErr).IsEmpty();
        await Assert.That(File.Exists(marker)).IsFalse();
    }

    /// <summary>A bare name is what the installer writes when kcap cannot find its own path, and exec looks it up on
    /// PATH. <c>true</c> stands in for a kcap found there.</summary>
    [Test]
    public async Task A_bare_binary_on_the_path_keeps_its_entry() {
        SkipWithoutConfigHooks();
        var marker = Tmp.PathTo("marker");
        Install("true", marker);

        Repo.CreateFile("a.txt", "x");
        var commit = Repo.CommitAll("first");

        await Assert.That(commit.StdErr).IsEmpty();
        await Assert.That(HasEntry()).IsTrue();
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
