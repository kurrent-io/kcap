namespace Capacitor.Cli.Core.History;

/// <summary>One input recorded into a session's history: the session's own transcript, or a nested agent's.</summary>
public sealed record HistorySource(string Vendor, string SessionId, string? AgentId) {
    /// <summary>The ids as the server files the stream.</summary>
    public static HistorySource Of(string vendor, string sessionId, string? agentId) =>
        new(vendor, SessionIds.Canonical(sessionId) ?? sessionId, SessionIds.Canonical(agentId) ?? agentId);

    /// <summary>Names the source within its session.</summary>
    public string Key => AgentId is null ? "root" : $"agent:{AgentId}";
}
