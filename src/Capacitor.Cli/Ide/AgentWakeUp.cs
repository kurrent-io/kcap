namespace Capacitor.Cli.Ide;

/// <param name="Claimed">The server is sending it, so it can no longer be cancelled.</param>
internal sealed record AgentWakeUp(string Id, DateTimeOffset FireAt, string Prompt, bool Claimed);
