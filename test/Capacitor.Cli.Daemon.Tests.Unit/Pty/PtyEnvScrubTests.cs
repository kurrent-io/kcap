using Capacitor.Cli.Daemon.Pty;
using Capacitor.Cli.Daemon.Pty.Unix;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Pty;

public class PtyEnvScrubTests {
    [Test]
    public async Task Provider_keys_are_dropped_by_pty_implementations() {
        await Assert.That(PtyEnvScrub.ClaudeSessionVars).IsEquivalentTo(new[] {
            "ANTHROPIC_API_KEY",
            "ANTHROPIC_API_KEY_CLAUDE_CODE_BACKUP"
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Daemon_supervision_vars_are_shared_by_pty_implementations() {
        await Assert.That(PtyEnvScrub.DaemonSupervisionVars).IsEquivalentTo(new[] {
            "KCAP_DAEMON_SUPERVISED",
            "XPC_SERVICE_NAME",
            "INVOCATION_ID",
            "SYSTEMD_EXEC_PID"
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Hosted_agent_vars_are_shared_by_pty_implementations() {
        await Assert.That(PtyEnvScrub.HostedAgentVars).IsEquivalentTo(new[] {
            "KCAP_AGENT_ID",
            "KCAP_RENDERED_AGENT",
            "KCAP_DAEMON_URL",
            "KCAP_SESSION_KIND",
            "KCAP_FLOW_ROLE",
            "KCAP_DAEMON_AGENT_ID"
        }, CollectionOrdering.Matching);
    }

    /// <summary>A daemon started from inside a Claude Code session inherits that session's variables; a hosted agent
    /// would then talk to the launching session's messaging socket or read as its child. A PTY child gets none of them,
    /// but keeps what the launch sets on purpose and what configures Claude for the user (a Bedrock or Vertex account).</summary>
    [Test, NotInParallel]
    [Arguments("CLAUDECODE")]
    [Arguments("CLAUDE_CODE_SSE_PORT")]
    [Arguments("CLAUDE_ENV_FILE")]
    [Arguments("CLAUDE_CODE_MESSAGING_SOCKET")]
    [Arguments("CLAUDE_CODE_MESSAGING_TOKEN")]
    [Arguments("CLAUDE_CODE_SESSION_ATTENDED")]
    [Arguments("CLAUDE_CODE_EXECPATH")]
    [Arguments("CLAUDE_PID")]
    [Arguments("CLAUDE_EFFORT")]
    public async Task A_pty_child_does_not_inherit_the_launching_claude_session(string name) {
        using var inherited = EnvScope.Exclusive(name, "inherited-from-the-daemons-shell");
        using var bedrock   = EnvScope.Exclusive("CLAUDE_CODE_USE_BEDROCK", "1");

        var env = UnixPtyProcess.BuildChildEnv(new() { ["CLAUDE_CODE_AUTO_CONNECT_IDE"] = "false" }, removeEnv: null, cols: 80, rows: 24);

        await Assert.That(env.ContainsKey(name)).IsFalse();
        await Assert.That(env["CLAUDE_CODE_AUTO_CONNECT_IDE"]).IsEqualTo("false");
        await Assert.That(env["CLAUDE_CODE_USE_BEDROCK"]).IsEqualTo("1");
    }

    /// <summary>Only the launching session's own variables go: every other `CLAUDE_CODE_*` setting configures Claude for
    /// the user (a git-bash path on Windows, a gateway's client certificate, telemetry) and reaches the hosted agent.</summary>
    [Test, NotInParallel]
    [Arguments("CLAUDE_CODE_GIT_BASH_PATH")]
    [Arguments("CLAUDE_CODE_CLIENT_CERT")]
    [Arguments("CLAUDE_CODE_ENABLE_TELEMETRY")]
    [Arguments("CLAUDE_CODE_MAX_OUTPUT_TOKENS")]
    public async Task A_user_setting_of_the_same_prefix_reaches_the_pty_child(string name) {
        using var setting = EnvScope.Exclusive(name, "the-users-setting");

        var env = UnixPtyProcess.BuildChildEnv(null, removeEnv: null, cols: 80, rows: 24);

        await Assert.That(env[name]).IsEqualTo("the-users-setting");
    }

    /// <summary>Every other hosted spawn (ACP vendors, Pi, Muse, Antigravity through the launch markers, and Codex's app
    /// server) seeds its child from the daemon's environment: the same variables leave it.</summary>
    [Test]
    public async Task A_non_pty_child_environment_drops_the_launching_claude_session() {
        static Dictionary<string, string?> Seeded() => new(StringComparer.Ordinal) {
            ["CLAUDECODE"] = "1", ["CLAUDE_CODE_SESSION_ID"] = "s", ["CLAUDE_CODE_MESSAGING_SOCKET"] = "/tmp/sock",
            ["CLAUDE_PID"] = "42", ["CLAUDE_EFFORT"] = "high", ["CLAUDE_CODE_USE_VERTEX"] = "1", ["PATH"] = "/bin",
            ["CLAUDE_CODE_CLIENT_CERT"] = "/certs/me.pem",
        };
        var markers = Seeded();
        var codex   = Seeded();

        Capacitor.Cli.Daemon.Services.HostedLaunchMarkers.Apply(markers, new Capacitor.Cli.Daemon.Services.RuntimeStartContext(
            AgentId: "a-1", Vendor: "cursor", SourceRepoPath: "/r", Worktree: new Capacitor.Cli.Daemon.Services.WorktreeInfo("/r", "b", "/r"),
            Prompt: null, Model: null, Effort: null, Tools: null, IsReview: false, IsReviewFlow: false, Review: null, Cols: 80, Rows: 24,
            ServerUrl: "", DaemonBridgeUrl: null, CapacitorPath: "kcap"));
        Capacitor.Cli.Daemon.Harness.Codex.CodexHostedAgentRuntimeFactory.ApplyChildEnv(codex, new Dictionary<string, string>(), []);

        foreach (var env in new[] { markers, codex }) {
            await Assert.That(env.Keys.Where(k => k.StartsWith("CLAUDE", StringComparison.Ordinal)).ToArray())
                .IsEquivalentTo(["CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_CLIENT_CERT"]);
            await Assert.That(env["PATH"]).IsEqualTo("/bin");
        }
    }

    /// <summary>A PTY vendor other than Claude or Codex sets none of these for its children, so a value
    /// inherited from the daemon's shell would name that shell's session to the child's MCP servers. The
    /// values are seeded here, so a child without them is the scrub's own doing; the overlay names only
    /// the lookup, as a hosted launch's does.</summary>
    [Test, NotInParallel]
    [Arguments("CLAUDE_CODE_SESSION_ID")]
    [Arguments("KCAP_SESSION_ID")]
    [Arguments("CODEX_THREAD_ID")]
    public async Task A_pty_child_does_not_inherit_another_harnesss_session(string name) {
        using var inherited = EnvScope.Exclusive(name, "inherited-from-the-daemons-shell");

        var env = UnixPtyProcess.BuildChildEnv(new() { ["KCAP_DAEMON_AGENT_ID"] = "agent-1" }, removeEnv: null, cols: 80, rows: 24);

        await Assert.That(env.TryGetValue(name, out var value) ? value : null).IsNotEqualTo("inherited-from-the-daemons-shell");
        await Assert.That(env["KCAP_DAEMON_AGENT_ID"]).IsEqualTo("agent-1");
    }
}
