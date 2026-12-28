namespace Capacitor.Cli.Ide;

/// <param name="Removes">Ids of the agents that left the subscription.</param>
internal sealed record AgentsChanged(string SubscriptionId, AgentEntry[] Upserts, string[] Removes);
