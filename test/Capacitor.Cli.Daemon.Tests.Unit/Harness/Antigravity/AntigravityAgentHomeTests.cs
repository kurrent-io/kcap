using Capacitor.Cli.Daemon.Harness.Antigravity;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity;

public class AntigravityAgentHomeTests {
    [TempDir] public required TempDir Tmp { get; init; }

    string Home(string agentId) {
        var home = AntigravityReviewerHome.CreateAt(Tmp.Path, AntigravityAgentHome.PathFor(Tmp.Path, agentId), [], false, reuse: false);
        File.WriteAllText(Path.Combine(home, ".gemini", "conversation.db"), "history");

        return home;
    }

    /// <summary>A home whose runtime has not confirmed its children gone is left to the boot sweep by the release that
    /// ends its agent, which also stops tracking it; a vacated home is deleted.</summary>
    [Test]
    public async Task Release_deletes_a_vacated_home_and_stops_tracking_one_in_use() {
        var inUse    = Home("agent-1");
        var vacated  = Home("agent-2");

        AntigravityAgentHome.Occupy(inUse);
        AntigravityAgentHome.Release(Tmp.Path, "agent-1", NullLogger.Instance);
        await Assert.That(Directory.Exists(inUse)).IsTrue();
        AntigravityAgentHome.Release(Tmp.Path, "agent-1", NullLogger.Instance);
        await Assert.That(Directory.Exists(inUse)).IsFalse();

        AntigravityAgentHome.Occupy(vacated);
        AntigravityAgentHome.Vacate(vacated);
        AntigravityAgentHome.Release(Tmp.Path, "agent-2", NullLogger.Instance);
        await Assert.That(Directory.Exists(vacated)).IsFalse();
    }

    /// <summary>The boot sweep keeps the home of every agent a resume may still reopen and leaves reviewer homes to
    /// their own sweep.</summary>
    [Test]
    public async Task The_sweep_keeps_live_agents_homes_and_reviewer_homes_and_removes_the_rest() {
        var live     = Home("live-agent");
        var orphan   = Home("ended-agent");
        var reviewer = AntigravityReviewerHome.Create(Tmp.Path, "epoch", "reviewer", [], grantInjectedMcpTools: true);

        AntigravityAgentHome.SweepOrphans(Tmp.Path, stem => stem == AgentFileNames.For("live-agent"), NullLogger.Instance);

        await Assert.That(Directory.Exists(live)).IsTrue();
        await Assert.That(Directory.Exists(orphan)).IsFalse();
        await Assert.That(Directory.Exists(reviewer)).IsTrue();
    }
}
