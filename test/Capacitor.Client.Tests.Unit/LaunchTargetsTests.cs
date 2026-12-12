using Capacitor.Cli.Core;
using Capacitor.Remote.Models;

namespace Capacitor.Client.Tests.Unit;

public class LaunchTargetsTests {
    static DaemonInfo Daemon(string name, string? owner = "me", string? machine = "elsewhere") =>
        new() { Name = name, OwnerUserId = owner, MachineId = machine };

    [Test]
    public async Task Only_this_machines_own_daemon_name_is_its_twin() {
        await Assert.That(LaunchTargets.IsLocalTwin(Daemon("laptop", machine: "here"), "here", "laptop")).IsTrue();
        await Assert.That(LaunchTargets.IsLocalTwin(Daemon("laptop", machine: "there"), "here", "laptop")).IsFalse();
        await Assert.That(LaunchTargets.IsLocalTwin(Daemon("box", machine: "here"), "here", "laptop")).IsFalse();
        await Assert.That(LaunchTargets.IsLocalTwin(Daemon("laptop", machine: "here"), null, "laptop")).IsFalse();
    }

    [Test]
    public async Task This_machines_entry_is_its_twin_or_else_found_by_name() {
        var twin = Daemon("laptop", owner: "legacy", machine: "here");
        var named = Daemon("laptop", machine: null);
        var other = Daemon("laptop", owner: "them", machine: null);

        await Assert.That(LaunchTargets.LocalEntry([named, twin], "here", "laptop", owner => owner == "me")).IsSameReferenceAs(twin);
        await Assert.That(LaunchTargets.LocalEntry([other, named], "here", "laptop", owner => owner == "me")).IsSameReferenceAs(named);
        await Assert.That(LaunchTargets.LocalEntry([named], "here", "laptop", null)).IsSameReferenceAs(named);
        await Assert.That(LaunchTargets.LocalEntry([named, other], "here", "laptop", null)).IsNull();
    }

    [Test]
    public async Task Own_remote_daemons_leave_out_other_owners_and_the_twin() {
        var daemons = new[] { Daemon("box"), Daemon("theirs", owner: "them"), Daemon("laptop", machine: "here") };

        var own = LaunchTargets.OwnRemote(daemons, owner => owner == "me", "here", "laptop");

        await Assert.That(own.Select(d => d.Name)).IsEquivalentTo(["box"]);
    }

    [Test]
    public async Task Existing_repositories_keep_their_order_normalized_once_each_with_missing_ones_dropped() {
        using var dir = new TempDir();
        var worktree = Path.Combine(dir.Path, "wt");
        Directory.CreateDirectory(worktree);

        var found = await LaunchTargets.ExistingRepositoriesAsync([dir.Path, null, "", Path.Combine(dir.Path, "gone"), worktree + "/"]);

        await Assert.That(found).IsEquivalentTo([PlatformPaths.Normalize(dir.Path), PlatformPaths.Normalize(worktree)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }
}
