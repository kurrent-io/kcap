using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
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

    /// Keys the exporter writes. They keep their names so the file stays ATIF; every other key is recorded data.
    static readonly HashSet<string> StructuralKeys = new(StringComparer.Ordinal) {
        "schema_version", "session_id", "trajectory_id", "agent", "name", "version", "model_name", "steps", "final_metrics",
        "total_steps", "notes", "extra", "kcap", "step_id", "source", "message", "timestamp", "reasoning_content",
        "tool_calls", "tool_call_id", "function_name", "arguments", "observation", "results", "source_call_id", "content",
        "metrics", "prompt_tokens", "completion_tokens", "cached_tokens", "kcap_usage", "cache_creation_input_tokens",
        "context_management", "event_type", "event_number", "extensions", "encrypted_reasoning_omitted", "repo", "owner",
        "branch", "start_sha", "url", "start_branch", "start_source", "pr", "number", "omitted_event_types",
        "repository_snapshot_available", "unattributed_usage_backfills", "export_scope", "excluded_subagent_ids",
        "subagent_trajectories", "action", "status", "is_error", "exit_code", "kind", "command", "paths", "cwd", "text",
        "shape", "drive", "segments"
    };

    static readonly string[] SpellableSlots = ["N", "D", "B", "P", "X"];

    internal static void Redact(JsonNode root, IReadOnlyList<string> values) {
        var protocol = new HashSet<(JsonObject, string)>();
        // Exporter-written keys that are only a location: their name stays, the recorded value still gets redacted.
        var written = new HashSet<(JsonObject, string)>();
        // A session id has several spellings and the file writes the dashed one, so a list made against any
        // spelling of this session still hides it. Recorded data keeps the exact text the operator listed.
        var session = root is JsonObject trajectory ? AtifExporter.Text(trajectory, "session_id") : null;
        var supplied = values.SelectMany(value => IsThisSession(value) ? Spellings(value) : [value])
            .Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
        // A listed value whose own credential fragment automatic masking replaces is still listed, in the
        // form the masked text ends up holding. Both compete in one longest-first pass, so a listed title
        // wins over its masked form's shorter parts; a property name only takes the exact listed values.
        var maskedValues = supplied.Select(value => SecretRedactor.RedactValue(value, keyIsSecret: false)).OfType<string>().ToArray();
        var replacements = supplied.Concat(maskedValues).Distinct(StringComparer.Ordinal)
            .OrderByDescending(value => value.Length).ToArray();
        if (root is JsonObject top) KeepProtocol(top);
        RedactNode(root, false);

        void KeepProtocol(JsonObject trajectory) {
            protocol.Add((trajectory, "schema_version"));
            if (trajectory["steps"] is JsonArray steps)
                foreach (var step in steps.OfType<JsonObject>()) protocol.Add((step, "source"));
            if (trajectory["extra"]?["kcap"] is JsonObject kcap) written.Add((kcap, "title"));
            if (trajectory["subagent_trajectories"] is JsonArray children)
                foreach (var child in children.OfType<JsonObject>()) KeepProtocol(child);
        }

        void RedactNode(JsonNode current, bool inSecret) {
            if (current is JsonObject obj) {
                // Secrecy is judged on the recorded name, before a literal replacement can hide it.
                foreach (var (original, key) in RenameKeys(obj)) {
                    if (protocol.Contains((obj, key))) continue;
                    var secret = inSecret || SecretRedactor.IsSecretKey(original);
                    if (obj[key] is JsonValue value && value.TryGetValue<string>(out var text)) obj[key] = RedactText(text, secret);
                    else if (obj[key] is { } child) RedactNode(child, secret);
                }
            } else if (current is JsonArray array) {
                for (var i = 0; i < array.Count; i++) {
                    if (array[i] is JsonValue value && value.TryGetValue<string>(out var text)) array[i] = RedactText(text, inSecret);
                    else if (array[i] is { } child) RedactNode(child, inSecret);
                }
            }
        }

        (string Original, string Key)[] RenameKeys(JsonObject obj) {
            var renamed = obj.Select(pair => (Original: pair.Key, Key: StructuralKeys.Contains(pair.Key) || written.Contains((obj, pair.Key)) ? pair.Key : Replace(pair.Key, supplied), pair.Value)).ToArray();
            if (renamed.All(pair => pair.Key == pair.Original)) return [.. renamed.Select(pair => (pair.Original, pair.Key))];
            if (renamed.Select(pair => pair.Key).Distinct(StringComparer.Ordinal).Count() != renamed.Length)
                throw new JsonException("Redaction made two recorded property names identical; the export was not written.");
            obj.Clear();
            foreach (var (_, key, value) in renamed) obj[key] = value;
            return [.. renamed.Select(pair => (pair.Original, pair.Key))];
        }

        // Automatic masking decides on the recorded text, so a listed value that is a credential's label
        // cannot hide the credential behind it. Whatever it leaves of a listed value is replaced next.
        string RedactText(string text, bool secret) =>
            Replace(SecretRedactor.RedactValue(text, secret) ?? text, replacements);

        static string Replace(string text, IReadOnlyList<string> values) {
            foreach (var value in values) text = text.Replace(value, "[REDACTED]", StringComparison.Ordinal);
            return text;
        }

        bool IsThisSession(string value) =>
            session is not null && SessionIds.Canonical(value) == SessionIds.Canonical(session);

        static IEnumerable<string> Spellings(string value) {
            if (!Guid.TryParse(value, out var guid)) return [value];
            return SpellableSlots
                .SelectMany(format => new[] { guid.ToString(format), guid.ToString(format).ToUpperInvariant() })
                .Prepend(value);
        }
    }
}
