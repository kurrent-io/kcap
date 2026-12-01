using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Harness.Claude;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Claude;

/// <summary>A guest's attachments live in the daemon store, outside the tree it works in, so Claude is told it may read
/// there.</summary>
public class ClaudeLauncherSharedTreeTests {
    const string Store = "/state/attachments/guest";

    [TempHome] public required TempHome Home { get; init; }

    ClaudeLauncher NewLauncher() =>
        new(new DaemonConfig { ClaudePath = "claude", ServerUrl = "", CapacitorPath = "kcap" }, TestHarnesses.Under(Home), NullLogger<ClaudeLauncher>.Instance);

    [Test]
    [Arguments(WorkLocation.Shared, Store, true)]
    [Arguments(WorkLocation.Shared, null, false)]
    [Arguments(WorkLocation.OwnedWorktree, Store, false)]
    public async Task A_shared_launch_with_attachments_may_read_the_store(WorkLocation work, string? store, bool added) {
        var ctx = new LauncherContext(
            AgentId: "guest", SourceRepoPath: "/tmp/tree", Worktree: WorktreeInfo.Borrowed("/tmp/tree"),
            Prompt: null, Model: null, Effort: null, Tools: null,
            IsReview: false, IsReviewFlow: false, Review: null, ReviewLaunch: null) { Work = work, AttachmentsDirectory = store };

        var args = NewLauncher().BuildArgs(ctx).Args;

        var at = Array.IndexOf(args, "--add-dir");
        await Assert.That(at >= 0 ? args[at + 1] : null).IsEqualTo(added ? Store : null);
    }
}
