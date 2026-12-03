using Capacitor.Cli.Core;
using Capacitor.Cli.Recording.PrDetection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Recording.Tests.Unit;

public class GitHookProbeTests {
    const string Session = "s1";
    const string Binary = "/opt/kcap";
    const string HookFile = "/h/.config/kcap/git-hook.gitconfig";

    // The whole command older kcap wrote into the git config itself, which stays there until a refresh moves it.
    const string Invocation = "'/opt/kcap' git-hook";

    static string Command(string binary = Binary) => GitHookProbe.CommandFor(binary, HookFile);

    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    readonly FakeTimeProvider _time = new();

    static CommandRunner Git(string? hookList, string? command) => (_, arguments, _, _) =>
        Task.FromResult(arguments.StartsWith("hook list", StringComparison.Ordinal) ? hookList : command);

    Task<bool> Covers(bool claimed, CommandRunner run, string sessionId = Session) =>
        GitHookProbe.CoversAsync(sessionId, "/repo", _ => claimed, Binary, HookFile, _time, run);

    [Test]
    [Arguments("kcap", true)]
    [Arguments("husky\nkcap\n", true)]
    [Arguments("disabled\tkcap", false)]
    [Arguments(null, false)]
    public async Task Only_an_enabled_kcap_entry_counts_as_listed(string? hookList, bool listed) =>
        await Assert.That(GitHookProbe.ListedIn(hookList)).IsEqualTo(listed);

    [Test]
    public async Task A_claimed_session_with_this_binarys_hook_is_covered() =>
        await Assert.That(await Covers(claimed: true, Git("kcap", Command()))).IsTrue();

    [Test]
    public async Task An_entry_older_kcap_wrote_for_this_binary_covers() =>
        await Assert.That(await Covers(claimed: true, Git("kcap", Invocation))).IsTrue();

    [Test]
    public async Task A_session_no_live_agent_claims_is_not_covered_and_runs_no_git() {
        var ran = false;

        await Assert.That(await Covers(claimed: false, (_, _, _, _) => {
            ran = true;

            return Task.FromResult<string?>("kcap");
        })).IsFalse();

        await Assert.That(ran).IsFalse();
    }

    /// <summary>An entry left by a moved or removed kcap is listed and runs nothing.</summary>
    [Test]
    public async Task A_hook_entry_naming_another_binary_does_not_cover() {
        await Assert.That(await Covers(claimed: true, Git("kcap", "'/gone/kcap' git-hook"))).IsFalse();
        await Assert.That(await Covers(claimed: true, Git("kcap", Command("/gone/kcap")))).IsFalse();
    }

    /// <summary>A repository can override the command, and one that only looks like kcap's can skip it.</summary>
    [Test]
    [Arguments("echo '/opt/kcap' git-hook")]
    [Arguments("[ -n \"$CI\" ] && exit 0; '/opt/kcap' git-hook")]
    public async Task A_command_kcap_did_not_write_does_not_cover(string command) =>
        await Assert.That(await Covers(claimed: true, Git("kcap", command))).IsFalse();

    [Test]
    public async Task A_hook_git_does_not_list_does_not_cover() =>
        await Assert.That(await Covers(claimed: true, Git("husky", Invocation))).IsFalse();

    [Test]
    public async Task A_session_is_observed_as_covered_and_a_subagent_as_its_parents() {
        await Assert.That(await GitHookProbe.ObservationAsync(Config.Root, Session, null, "/repo", _ => true, Binary, HookFile, _time, Git("kcap", Command())))
            .IsTypeOf<CommitObservation.Covered>();
        await Assert.That(await GitHookProbe.ObservationAsync(Config.Root, Session, "a1", "/repo", _ => true, Binary, HookFile, _time, Git("kcap", Command())))
            .IsTypeOf<CommitObservation.Subagent>();
    }

    [Test]
    public async Task An_uncovered_session_is_observed_as_uncovered() =>
        await Assert.That(await GitHookProbe.ObservationAsync(Config.Root, Session, null, "/repo", _ => false, Binary, HookFile, _time, Git("kcap", Command())))
            .IsTypeOf<CommitObservation.Uncovered>();

    [Test, RunOn(OS.Windows)]
    public async Task The_hook_invocation_quotes_the_binary_for_sh_with_forward_slashes() =>
        await Assert.That(GitHookProbe.InvocationFor(@"C:\it's\kcap.exe")).IsEqualTo("""'C:/it'\''s/kcap.exe' git-hook""");

    /// <summary>A backslash is part of a Unix file name, so turning it into a slash names another file.</summary>
    [Test, ExcludeOn(OS.Windows)]
    public async Task The_hook_invocation_keeps_a_backslash_in_a_unix_path() =>
        await Assert.That(GitHookProbe.InvocationFor(@"/opt/a\b/kcap")).IsEqualTo(@"'/opt/a\b/kcap' git-hook");

    [Test]
    public async Task The_hook_command_quotes_every_path_for_sh() {
        var command = GitHookProbe.CommandFor("/opt/it's/kcap", "/home/it's/.config/kcap/git-hook.gitconfig");

        await Assert.That(command).StartsWith("""[ -f '/opt/it'\''s/kcap' ]""");
        await Assert.That(command).Contains("""'/home/it'\''s/.config/kcap/git-hook.gitconfig'""");
        await Assert.That(command).EndsWith(GitHookProbe.InvocationFor("/opt/it's/kcap"));
    }
}
