using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Http;

internal sealed class TrajectoryApi(ICapacitorHttpClient http, CapacitorServer server, TimeProvider time) : ITrajectoryApi {
    public Task<JsonObject> GetSessionAsync(string sessionId, CancellationToken ct = default) =>
        ReadAsync($"/api/sessions/{Uri.EscapeDataString(sessionId)}/summary", SessionNotFound(sessionId), ct);

    public async Task<JsonArray> GetEventsAsync(string sessionId, string? agentId = null, CancellationToken ct = default) {
        var path = agentId is null
            ? $"/api/sessions/{Uri.EscapeDataString(sessionId)}/events"
            : $"/api/sessions/{Uri.EscapeDataString(sessionId)}/agents/{Uri.EscapeDataString(agentId)}/events";
        var notFound = agentId is null
            ? SessionNotFound(sessionId)
            : $"Subagent not found in session {Display(sessionId)}: {HttpClientExtensions.StripControlCharacters(agentId)}.";
        var events = new JsonArray();
        var from = 0;
        long? tail = null;
        long previous = -1;
        while (true) {
            var page = await ReadAsync($"{path}?from={from}&limit=500", notFound, ct);
            tail ??= page["last_event_number"]?.GetValue<long>()
                ?? throw new JsonException("Event page has no tail revision.");
            if (page["events"] is not JsonArray batch) throw new JsonException("Event page has no events.");
            foreach (var node in batch) {
                if (node is not JsonObject evt) throw new JsonException("Invalid event envelope.");
                var revision = evt["event_number"]?.GetValue<long>() ?? throw new JsonException("Event has no revision.");
                if (revision <= previous) throw new JsonException("Event revisions did not advance.");
                previous = revision;
                if (revision > tail) throw new JsonException("Event stream moved past its advertised tail before delivering it.");
                events.Add(evt.DeepClone());
                if (revision == tail) return events;
            }
            if (page["next_from"] is null) throw new JsonException("Event page ended before its advertised tail; a pagination-capable server is required.");
            var next = page["next_from"]!.GetValue<int>();
            if (batch.Count == 0 || next <= from) throw new JsonException("Event pagination did not advance.");
            from = next;
        }
    }

    async Task<JsonObject> ReadAsync(string path, string notFound, CancellationToken ct) {
        using var response = await CapacitorApiRequests.SendAsync(http, server,
            (client, token) => client.GetWithRetryAsync(server.Url + path, time, ct: token), ct);
        if (!response.IsSuccessStatusCode) {
            // A session or agent stream the caller may not see, and one that is not there, are one answer
            // on the wire. Naming the internal path would say less than that and leak the route.
            if (response.StatusCode == HttpStatusCode.NotFound) throw new CapacitorApiException(404, notFound);
            var failure = await CapacitorApiRequests.FailureAsync(response);
            throw new CapacitorApiException((int)response.StatusCode, $"Could not read {path.Split('?')[0]}: {failure.Message}");
        }
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject
            ?? throw new JsonException("Expected a JSON object from the trajectory API.");
    }

    // An identifier carrying a control character is not that identifier: it came from a command line or
    // a recorded agent id, and printing it raw lets it drive the terminal that reads the diagnostic.
    static string Display(string sessionId) => HttpClientExtensions.StripControlCharacters(SessionIds.Display(sessionId));

    static string SessionNotFound(string sessionId) =>
        $"Session not found: {Display(sessionId)}. It may not be visible to this account.";
}
