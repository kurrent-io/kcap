using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Http;

public interface ITrajectoryApi {
    Task<JsonObject> GetSessionAsync(string sessionId, CancellationToken ct = default);
    Task<JsonArray> GetEventsAsync(string sessionId, string? agentId = null, CancellationToken ct = default);
}
