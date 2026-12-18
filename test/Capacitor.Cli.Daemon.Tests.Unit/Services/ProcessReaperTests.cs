using System.Diagnostics;
using System.Globalization;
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

        try {
            var childPid      = int.Parse((await agent.StandardOutput.ReadLineAsync())!, CultureInfo.InvariantCulture);
            var agentIdentity = ProcessIdentity.Capture(agent.Id)!;
            var childIdentity = ProcessIdentity.Capture(childPid)!;
            await Assert.That(ProcessIdentity.Matches(childPid, childIdentity)).IsTrue();

            var gone = await ProcessReaper.ReapByIdentityAsync(
                agent.Id, agentIdentity, "agent", NullLogger.Instance, TimeProvider.System, CancellationToken.None);

            await Assert.That(gone).IsTrue();
            await Assert.That(ProcessIdentity.Matches(childPid, childIdentity)).IsFalse();
        } finally {
            try { agent.Kill(entireProcessTree: true); } catch { /* already gone */ }
        }
    }
}
