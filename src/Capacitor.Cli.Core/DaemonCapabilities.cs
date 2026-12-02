namespace Capacitor.Cli.Core;

/// <summary>The tokens of <see cref="DaemonConnect.Capabilities"/>, as the server spells them.</summary>
public static class DaemonCapabilities {
    /// <summary>The daemon registers attached agents: terminal sessions it steers through a Claude Code mod, with the
    /// <c>mod</c> runtime transport and no launch.</summary>
    public const string Steering = "steering/1";

    /// <summary>The daemon takes <c>CompactAgent</c>: it compacts a hosted agent's context itself, refusing while a
    /// prompt is open and dropping a request while one is already queued or running.</summary>
    public const string Compaction = "compact/1";

    /// <summary>The daemon handles <c>LaunchAgentCommand.ContextSeed</c>, <c>SeedAgentHistory</c> and <c>ReadContextSeed</c>.</summary>
    public const string ContextSeed = "context-seed/1";

    /// <summary>The daemon injects <c>kcap-context</c> per <c>LaunchAgentCommand.ContextTools</c> and forwards <c>ReadContextLog</c>.</summary>
    public const string ContextServer = "context-mcp/1";

    /// <summary>The daemon handles <c>LaunchAgentCommand.SharedWorkspace</c>, <c>AdoptSharedWorkspace</c> and <c>ReleaseSharedWorkspace</c>.</summary>
    public const string SharedWorkspace = "shared-workspace/1";

    /// <summary>The daemon runs a launch carrying both <c>ResumeInPlace</c> and <c>SharedWorkspace</c>: it joins the held
    /// tree and resumes the session there.</summary>
    public const string SharedWorkspaceResume = "shared-workspace-resume/1";

    /// <summary>The daemon launches with <c>LaunchAgentCommand.Posture</c> and handles <c>SetAgentPosture</c>.</summary>
    public const string AgentPosture = "agent-posture/1";

    /// <summary>The daemon handles <c>StopAgentKeepingSession</c>: it stops the agent without ending its session, so a
    /// resume can claim it.</summary>
    public const string StopKeepingSession = "stop-keeping-session/1";

    /// <summary>The daemon calls <c>ReportDaemonShuttingDown</c> before it stops or keeps any agent, and from then on
    /// refuses input and launches.</summary>
    public const string ShutdownNotice = "shutdown-notice/1";
}
