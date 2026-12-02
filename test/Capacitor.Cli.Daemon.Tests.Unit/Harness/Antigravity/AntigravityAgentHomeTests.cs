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

    /// <summary>A runtime whose children were not confirmed gone may still be writing into the home, so its release
    /// leaves the home to the boot sweep; once the runtime vacates it, the release deletes it.</summary>
    [Test]
    public async Task Release_deletes_the_home_only_once_its_runtime_has_vacated_it() {
        var home = Home("agent-1");

        AntigravityAgentHome.Occupy(home);
        AntigravityAgentHome.Release(Tmp.Path, "agent-1", NullLogger.Instance);
        await Assert.That(Directory.Exists(home)).IsTrue();

        AntigravityAgentHome.Vacate(home);
        AntigravityAgentHome.Release(Tmp.Path, "agent-1", NullLogger.Instance);
        await Assert.That(Directory.Exists(home)).IsFalse();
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
