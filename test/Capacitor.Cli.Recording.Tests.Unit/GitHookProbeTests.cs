using Capacitor.Cli.Core;
using Capacitor.Cli.Recording.PrDetection;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Recording.Tests.Unit;

public class GitHookProbeTests {
    const string Session = "s1";
    const string Invocation = "'/opt/kcap' git-hook";

    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    readonly FakeTimeProvider _time = new();

    static CommandRunner Git(string? hookList, string? command) => (_, arguments, _, _) =>
        Task.FromResult(arguments.StartsWith("hook list", StringComparison.Ordinal) ? hookList : command);

    Task<bool> Covers(bool claimed, CommandRunner run, string sessionId = Session) =>
        GitHookProbe.CoversAsync(sessionId, "/repo", _ => claimed, Invocation, _time, run);

    [Test]
    [Arguments("kcap", true)]
    [Arguments("husky\nkcap\n", true)]
    [Arguments("disabled\tkcap", false)]
    [Arguments(null, false)]
    public async Task Only_an_enabled_kcap_entry_counts_as_listed(string? hookList, bool listed) =>
        await Assert.That(GitHookProbe.ListedIn(hookList)).IsEqualTo(listed);

    [Test]
    public async Task A_claimed_session_with_this_binarys_hook_is_covered() =>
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
    public async Task A_hook_entry_naming_another_binary_does_not_cover() =>
        await Assert.That(await Covers(claimed: true, Git("kcap", "'/gone/kcap' git-hook"))).IsFalse();

    [Test]
    public async Task A_guarded_hook_entry_for_this_binary_covers() =>
        await Assert.That(await Covers(claimed: true, Git("kcap", GitHookProbe.CommandFor("/opt/kcap", "/h/.gitconfig", "/h/m")))).IsTrue();

    [Test]
    public async Task A_guarded_hook_entry_for_another_binary_does_not_cover() =>
        await Assert.That(await Covers(claimed: true, Git("kcap", GitHookProbe.CommandFor("/gone/kcap", "/h/.gitconfig", "/h/m")))).IsFalse();

    [Test]
    public async Task A_hook_git_does_not_list_does_not_cover() =>
        await Assert.That(await Covers(claimed: true, Git("husky", Invocation))).IsFalse();

    [Test]
    public async Task A_session_is_observed_as_covered_and_a_subagent_as_its_parents() {
        await Assert.That(await GitHookProbe.ObservationAsync(Config.Root, Session, null, "/repo", _ => true, Invocation, _time, Git("kcap", Invocation)))
            .IsTypeOf<CommitObservation.Covered>();
        await Assert.That(await GitHookProbe.ObservationAsync(Config.Root, Session, "a1", "/repo", _ => true, Invocation, _time, Git("kcap", Invocation)))
            .IsTypeOf<CommitObservation.Subagent>();
    }

    [Test]
    public async Task An_uncovered_session_is_observed_as_uncovered() =>
        await Assert.That(await GitHookProbe.ObservationAsync(Config.Root, Session, null, "/repo", _ => false, Invocation, _time, Git("kcap", Invocation)))
            .IsTypeOf<CommitObservation.Uncovered>();

    [Test]
    public async Task The_hook_invocation_quotes_the_binary_for_sh_with_forward_slashes() =>
        await Assert.That(GitHookProbe.InvocationFor(@"C:\it's\kcap.exe")).IsEqualTo("""'C:/it'\''s/kcap.exe' git-hook""");

    [Test]
    public async Task The_guarded_command_quotes_every_path_for_sh() {
        var command = GitHookProbe.CommandFor(@"C:\it's\kcap.exe", @"C:\Users\it's\.gitconfig", @"C:\Users\it's\.config\kcap\git-hook-removed");

        await Assert.That(command).Contains("""'C:/Users/it'\''s/.gitconfig'""");
        await Assert.That(command).Contains("""'C:/Users/it'\''s/.config/kcap/git-hook-removed'""");
        await Assert.That(command).EndsWith(GitHookProbe.InvocationFor(@"C:\it's\kcap.exe"));
    }
}
