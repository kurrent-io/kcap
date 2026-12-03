using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Daemon.Harness.Claude;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Claude;

/// <summary>Claude agents launched back to back share one config: one that started first rewrites it from its own startup
/// copy and drops the trust entry the daemon wrote for the next, which then opens on the trust dialog. The guard puts the
/// entry back while that Claude starts.</summary>
public class ClaudeTrustGuardTests {
    [TempHome] public required TempHome Home { get; init; }
    [TempDir]  public required TempDir  Tmp  { get; init; }

    (ClaudePaths Paths, string ConfigJson, string Worktree) Seed() {
        var configDir = Tmp.CreateDir("claude-cfg");
        var worktree  = Tmp.CreateDir("wt");
        var paths     = new ClaudePaths(Home, configDir);
        ClaudeLauncher.TrustWorktreeInClaudeConfig(worktree, paths);
        return (paths, paths.UserConfigJson, worktree);
    }

    /// <summary>What an earlier Claude writes back: its own copy, which never had this worktree.</summary>
    static void RewriteWithoutTrust(string configJson) =>
        File.WriteAllText(configJson, """{ "numStartups": 4, "hasSeenAutoDefaultNudge": true, "projects": { "/elsewhere": {} } }""");

    static bool Trusted(string configJson, string worktree) =>
        JsonNode.Parse(File.ReadAllText(configJson))?["projects"]?[ClaudeLauncher.NormalizeClaudeProjectKey(worktree)]?["hasTrustDialogAccepted"]
            ?.GetValue<bool>() == true;

    [Test]
    public async Task A_trust_entry_another_claude_drops_while_this_one_starts_is_written_back() {
        var (paths, configJson, worktree) = Seed();
        var time  = new FakeTimeProvider();
        var guard = new ClaudeTrustGuard(time);

        guard.Hold(worktree, paths);
        RewriteWithoutTrust(configJson);
        time.Advance(ClaudeTrustGuard.Interval);

        await Assert.That(Trusted(configJson, worktree)).IsTrue();
        await Assert.That(JsonNode.Parse(File.ReadAllText(configJson))!["numStartups"]!.GetValue<int>()).IsEqualTo(4);
    }

    /// <summary>Past its start the config is Claude's to change: the guard lets go of the worktree.</summary>
    [Test]
    public async Task The_guard_lets_go_once_the_startup_window_passes() {
        var (paths, configJson, worktree) = Seed();
        var time  = new FakeTimeProvider();
        var guard = new ClaudeTrustGuard(time);

        guard.Hold(worktree, paths);
        time.Advance(ClaudeTrustGuard.Window + ClaudeTrustGuard.Interval);
        RewriteWithoutTrust(configJson);
        time.Advance(ClaudeTrustGuard.Interval);

        await Assert.That(Trusted(configJson, worktree)).IsFalse();
        await Assert.That(guard.HeldCount).IsEqualTo(0);
    }

    /// <summary>Only a launch whose trust Prepare wrote is held: a daemon-created or shared tree, never the user's own
    /// checkout.</summary>
    [Test]
    [Arguments(WorkLocation.OwnedWorktree, 1)]
    [Arguments(WorkLocation.Shared, 1)]
    [Arguments(WorkLocation.BorrowedCwd, 0)]
    [Arguments(WorkLocation.InPlace, 0)]
    public async Task A_spawned_claude_holds_the_trust_its_launch_wrote(WorkLocation work, int held) {
        var guard = new ClaudeTrustGuard(new FakeTimeProvider());
        var launcher = new ClaudeLauncher(new DaemonConfig { Name = "t", Binaries = TestBinaries.None },
            HarnessRegistry.Over(TestBinaries.None, DesktopAppProbe.Searching(Tmp.Path), ClaudeHarness.Over(new ClaudePaths(Home, null))),
            NullLogger<ClaudeLauncher>.Instance) { TrustGuard = guard };

        launcher.Spawned(new LauncherContext("a-1", "/tmp/repo", new WorktreeInfo(Tmp.CreateDir("wt"), "b", "/tmp/repo"),
            null, null, null, null, false, false, null, null) { Work = work });

        await Assert.That(guard.HeldCount).IsEqualTo(held);
    }
}
