namespace Capacitor.Cli.Ide;

/// <summary>What an agent takes besides a message, which every agent the viewer may message takes.</summary>
/// <param name="Shell">A shell command, run in the agent's folder by its coding tool.</param>
/// <param name="Uploads">Files uploaded with a message.</param>
internal sealed record AgentTakes(AgentTake Shell, AgentTake Uploads);
