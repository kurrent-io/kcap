namespace Capacitor.Client;

public delegate Task<StreamEventsFetch> SubagentEventsReader(string sessionId, string agentId, long from, CancellationToken ct);
