namespace Capacitor.Cli.Daemon.Services;

/// <summary>Stores the subagents of hosted sessions whose own transcript does not carry them.</summary>
interface IHostedSubagents {
    /// <summary>Follows the session's subagents until its agent is finished. Nothing happens for a vendor that needs no
    /// following, or for a session already followed. Never throws.</summary>
    void Start(string agentId, string vendor, string sessionId, string? model);

    /// <summary>Stores what is left of the agent's subagents, waiting at most <paramref name="budget"/>. Never throws.</summary>
    Task FinishAgentAsync(string agentId, TimeSpan budget);
}
