using Capacitor.App.Services;

namespace Capacitor.App.Tests.Unit.Services;

/// What the desktop app drops from an environment it inherited from an agent session's shell.
public class InheritedAgentEnvironmentTests {
    static Dictionary<string, string?> Env(params (string Name, string? Value)[] vars) =>
        vars.ToDictionary(v => v.Name, v => v.Value);

    [Test]
    public async Task A_hosted_agent_shell_loses_its_session_and_its_daemon_stamped_overrides() {
        var env = Env(
            ("KCAP_SESSION_ID", "8c10"), ("KCAP_AGENT_ID", "b960"), ("KCAP_SESSION_KIND", "hosted_agent"),
            ("KCAP_DAEMON_ID", "e9e3"), ("KCAP_DAEMON_URL", "http://127.0.0.1:1/t"),
            ("KCAP_URL", "https://kurrent.kcap.ai"), ("KCAP_PROFILE", "kurrent"), ("KCAP_DAEMON_NAME", "tony"),
            ("KCAP_CONFIG_DIR", "/Users/x/.config/kcap"), ("KCAP_COPILOT_TOKEN_CMD", "gh auth token"), ("PATH", "/usr/bin"));

        var dropped = InheritedAgentEnvironment.ToRemove(env);

        await Assert.That(dropped).Contains("KCAP_URL");
        await Assert.That(dropped).Contains("KCAP_PROFILE");
        await Assert.That(dropped).Contains("KCAP_DAEMON_NAME");
        await Assert.That(dropped).Contains("KCAP_SESSION_ID");
        await Assert.That(dropped).Contains("KCAP_AGENT_ID");
        await Assert.That(dropped).Contains("KCAP_DAEMON_URL");
        await Assert.That(dropped).DoesNotContain("KCAP_CONFIG_DIR");
        await Assert.That(dropped).DoesNotContain("KCAP_COPILOT_TOKEN_CMD");
        await Assert.That(dropped).DoesNotContain("PATH");
    }

    /// A private agent carries no agent id or session kind, only the daemon's server override and its own marker.
    [Test]
    public async Task A_private_agent_shell_loses_the_server_override_its_daemon_stamped() {
        var env = Env(("KCAP_PRIVATE_AGENT", "1"), ("KCAP_URL", "https://kurrent.kcap.ai"), ("PATH", "/usr/bin"));

        var dropped = InheritedAgentEnvironment.ToRemove(env);

        await Assert.That(dropped).IsEquivalentTo(["KCAP_PRIVATE_AGENT", "KCAP_URL"]);
    }

    [Test]
    public async Task Overrides_exported_outside_a_hosted_agent_are_kept() {
        var env = Env(("KCAP_URL", "http://localhost:5000"), ("KCAP_PROFILE", "dev"), ("KCAP_DAEMON_NAME", "dev"),
            ("KCAP_SESSION_ID", "terminal-session"));

        var dropped = InheritedAgentEnvironment.ToRemove(env);

        await Assert.That(dropped).IsEquivalentTo(["KCAP_SESSION_ID"]);
    }

    [Test]
    public async Task An_empty_hosted_marker_is_not_a_hosted_agent() {
        var env = Env(("KCAP_AGENT_ID", ""), ("KCAP_URL", "http://localhost:5000"));

        var dropped = InheritedAgentEnvironment.ToRemove(env);

        await Assert.That(dropped).IsEquivalentTo(["KCAP_AGENT_ID"]);
    }

    [Test]
    public async Task A_clean_launch_drops_nothing() {
        var dropped = InheritedAgentEnvironment.ToRemove(Env(("PATH", "/usr/bin"), ("HOME", "/Users/x")));

        await Assert.That(dropped).IsEmpty();
    }
}
