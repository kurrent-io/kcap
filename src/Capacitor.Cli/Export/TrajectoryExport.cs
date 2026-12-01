using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Recording;

namespace Capacitor.Cli.Export;

internal sealed class TrajectoryExport(ITrajectoryApi api) {
    public async Task<JsonObject> ReadAsync(string sessionId, CancellationToken ct = default, bool includeSubagents = true) {
        var metadata = await api.GetSessionAsync(sessionId, ct);
        var canonicalId = AtifExporter.Text(metadata, "session_id") ?? sessionId;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return await ReadTrajectory(null, 0);

        async Task<JsonObject> ReadTrajectory(string? agentId, int depth) {
            if (depth > 32 || seen.Count >= 1000) throw new JsonException("Subagent export limit exceeded.");
            var events = await api.GetEventsAsync(canonicalId, agentId, ct);
            var ownMetadata = agentId is null ? metadata : new JsonObject { ["vendor"] = metadata["vendor"]?.DeepClone() };
            var result = AtifExporter.Convert(canonicalId, ownMetadata, events, agentId);
            result["extra"]!["kcap"]!["export_scope"] = includeSubagents ? "tree" : "root";
            var children = new JsonArray();
            var excluded = new JsonArray();
            foreach (var evt in events.OfType<JsonObject>()) {
                if (AtifExporter.Text(evt, "event_type") is not ("SubagentStarted" or "SubagentCompleted")) continue;
                if ((evt["payload"] ?? evt["data"]) is not JsonObject body) continue;
                if (AtifExporter.Text(body, "agent_id") is not { Length: > 0 } id || !seen.Add(id)) continue;
                if (!includeSubagents) {
                    excluded.Add((JsonNode)JsonValue.Create(id)!);
                    continue;
                }
                children.Add((JsonNode)await ReadTrajectory(id, depth + 1));
            }
            if (children.Count > 0) result["subagent_trajectories"] = children;
            if (!includeSubagents) result["extra"]!["kcap"]!["excluded_subagent_ids"] = excluded;
            return result;
        }
    }

    internal static void Redact(JsonNode node, IReadOnlyList<string> values) {
        var protocol = new HashSet<(JsonObject, string)>();
        if (node is JsonObject trajectory) KeepProtocol(trajectory);
        RedactNode(node);

        void KeepProtocol(JsonObject trajectory) {
            protocol.Add((trajectory, "schema_version"));
            if (trajectory["steps"] is JsonArray steps)
                foreach (var step in steps.OfType<JsonObject>()) protocol.Add((step, "source"));
            if (trajectory["subagent_trajectories"] is JsonArray children)
                foreach (var child in children.OfType<JsonObject>()) KeepProtocol(child);
        }

        void RedactNode(JsonNode node) {
            if (node is JsonObject obj) {
                foreach (var key in obj.Select(pair => pair.Key).ToArray()) {
                    if (protocol.Contains((obj, key))) continue;
                    if (obj[key] is JsonValue value && value.TryGetValue<string>(out var text))
                        obj[key] = RedactText(text, SecretRedactor.IsSecretKey(key));
                    else if (obj[key] is { } child) RedactNode(child);
                }
            } else if (node is JsonArray array) {
                for (var i = 0; i < array.Count; i++) {
                    if (array[i] is JsonValue value && value.TryGetValue<string>(out var text)) array[i] = RedactText(text, false);
                    else if (array[i] is { } child) RedactNode(child);
                }
            }
        }

        string RedactText(string text, bool secret) {
            var redacted = SecretRedactor.RedactValue(text, secret) ?? text;
            foreach (var value in values) redacted = redacted.Replace(value, "[REDACTED]", StringComparison.Ordinal);
            return redacted;
        }
    }
}
