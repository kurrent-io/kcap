using System.Diagnostics;
using System.Globalization;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

public class ProcessReaperTests {
    /// <summary>Pins that reaping an agent started as a plain child process, which leads no process group, also ends
    /// what that agent started. The agent here is a shell that leaves a <c>sleep</c> running in the test host's own
    /// group, where a group signal cannot reach it.</summary>
    [Test]
    public async Task Reaping_an_agent_that_leads_no_process_group_ends_its_children() {
        if (OperatingSystem.IsWindows()) return; // Windows has no process groups and already tree-kills

        var psi = new ProcessStartInfo("sh", ["-c", "sleep 300 & echo $!; wait"]) {
            UseShellExecute = false, RedirectStandardOutput = true,
        };
        using var agent = Process.Start(psi)!;

        var     childPid      = 0;
        string? childIdentity = null;

        try {
            childPid      = int.Parse((await agent.StandardOutput.ReadLineAsync())!, CultureInfo.InvariantCulture);
            childIdentity = ProcessIdentity.Capture(childPid)!;

            var agentIdentity = ProcessIdentity.Capture(agent.Id)!;
            await Assert.That(Runs(childPid, childIdentity)).IsTrue();

            var gone = await ProcessReaper.ReapByIdentityAsync(
                agent.Id, agentIdentity, "agent", NullLogger.Instance, TimeProvider.System, CancellationToken.None);

            await Assert.That(gone).IsTrue();

            // A killed child stays listed as a zombie until its new parent collects it.
            for (var waited = 0; waited < 5000 && Runs(childPid, childIdentity); waited += 50) await Task.Delay(50);
            await Assert.That(Runs(childPid, childIdentity)).IsFalse();
        } finally {
            // A reap that missed the child has already orphaned it, out of reach of a tree kill of the shell.
            if (childIdentity is not null) ProcessTree.Kill(childPid, childIdentity);
            ProcessTree.Kill(agent);
        }
    }

    static bool Runs(int pid, string identity) => ProcessIdentity.IsAlive(pid) && ProcessIdentity.Matches(pid, identity);
}
