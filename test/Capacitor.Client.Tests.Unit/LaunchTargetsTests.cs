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
    public async Task Own_remote_daemons_leave_out_other_owners_and_the_twin() {
        var daemons = new[] { Daemon("box"), Daemon("theirs", owner: "them"), Daemon("laptop", machine: "here") };

        var own = LaunchTargets.OwnRemote(daemons, owner => owner == "me", "here", "laptop");

        await Assert.That(own.Select(d => d.Name)).IsEquivalentTo(["box"]);
    }

    [Test]
    public async Task Existing_repositories_are_normalized_once_each_and_missing_ones_dropped() {
        using var dir = new TempDir();
        var worktree = Path.Combine(dir.Path, "wt");
        Directory.CreateDirectory(worktree);

        var found = await LaunchTargets.ExistingRepositoriesAsync(
            [dir.Path, null, "", Path.Combine(dir.Path, "gone")], [worktree], _ => dir.Path);

        await Assert.That(found).IsEquivalentTo([PlatformPaths.Normalize(dir.Path)]);
    }
}
