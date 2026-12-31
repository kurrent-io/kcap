using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Recording;

namespace Capacitor.Cli.Export;

internal sealed class TrajectoryExport(ITrajectoryApi api) {
    public async Task<JsonObject> ReadAsync(string sessionId, CancellationToken ct = default, bool includeSubagents = true, bool includeResultEventNumber = false) {
        var metadata = await api.GetSessionAsync(sessionId, ct);
        var canonicalId = AtifExporter.Text(metadata, "session_id") ?? sessionId;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return await ReadTrajectory(null, 0);

        async Task<JsonObject> ReadTrajectory(string? agentId, int depth) {
            if (depth > 32 || seen.Count >= 1000) throw new JsonException("Subagent export limit exceeded.");
            var events = await api.GetEventsAsync(canonicalId, agentId, ct);
            var ownMetadata = agentId is null ? metadata : new JsonObject { ["vendor"] = metadata["vendor"]?.DeepClone() };
            var result = AtifExporter.Convert(canonicalId, ownMetadata, events, agentId, includeResultEventNumber);
            result["extra"]!["kcap"]!["export_scope"] = includeSubagents ? "tree" : "root";
            var children = new JsonArray();
            var excluded = new JsonArray();
            foreach (var evt in events.OfType<JsonObject>()) {
                if (AtifExporter.Text(evt, "event_type") is not ("SubagentStarted" or "SubagentCompleted")) continue;
                if ((evt["payload"] ?? evt["data"]) is not JsonObject body) continue;
                if (AtifExporter.Text(body, "agent_id") is not { Length: > 0 } id || !seen.Add(id)) continue;
                if (!includeSubagents) {
                    excluded.Add((JsonNode)JsonValue.Create(id));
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

    /// Keys the exporter writes under a trajectory's <c>extra.kcap</c> only. They keep their names there and nowhere
    /// else, because recorded data can carry the same names.
    static readonly string[] GeneratedKcapKeys = ["parent_session_id", "title"];

    /// Deliberately not the `[REDACTED]` marker automatic secret redaction writes: replacing a supplied
    /// value is a different act, and a reader must be able to tell them apart.
    internal const string SuppliedValueMarker = "[REDACTED-VALUE]";

    /// Replaces every occurrence of a supplied value and returns how many it replaced.
    internal static int Redact(JsonNode root, IReadOnlyList<string> values) {
        var replaced = 0;
        // An empty value would match at every offset and never advance; a repeated one adds no coverage.
        var supplied = values.Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        var protocol = new HashSet<(JsonObject, string)>();
        var named    = new HashSet<(JsonObject, string)>();
        if (root is JsonObject top) KeepProtocol(top);
        RedactNode(root, false);

        void KeepProtocol(JsonObject trajectory) {
            protocol.Add((trajectory, "schema_version"));
            if (trajectory["extra"]?["kcap"] is JsonObject kcap)
                foreach (var key in GeneratedKcapKeys) named.Add((kcap, key));
            if (trajectory["steps"] is JsonArray steps)
                foreach (var step in steps.OfType<JsonObject>()) protocol.Add((step, "source"));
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
            var renamed = obj.Select(pair => (Original: pair.Key, Key: StructuralKeys.Contains(pair.Key) || named.Contains((obj, pair.Key)) ? pair.Key : Literal(pair.Key), pair.Value)).ToArray();
            if (renamed.All(pair => pair.Key == pair.Original)) return [.. renamed.Select(pair => (pair.Original, pair.Key))];
            if (renamed.Select(pair => pair.Key).Distinct(StringComparer.Ordinal).Count() != renamed.Length)
                throw new JsonException("Redaction made two recorded property names identical; the export was not written.");
            obj.Clear();
            foreach (var (_, key, value) in renamed) obj[key] = value;
            return [.. renamed.Select(pair => (pair.Original, pair.Key))];
        }

        // Automatic secret redaction sees the text as recorded: masking a supplied value over a
        // credential's label ("password") first would hide what its pattern keys on. Its output is then
        // read for supplied values, which a secret-named field skips because automatic redaction masks
        // that value whole; a listed value spelling part of a marker relabels it, and it stays masked.
        string RedactText(string text, bool secret) {
            var automatic = SecretRedactor.RedactValue(text, secret);
            if (secret) return automatic ?? text;
            return Literal(automatic ?? text);
        }

        string Literal(string text) {
            if (supplied.Length == 0 || !supplied.Any(value => text.Contains(value, StringComparison.Ordinal))) return text;
            // Coverage of the text itself, so a listed value is never published in part because another
            // one overlapped it, and the bookkeeping cannot outgrow the string being redacted.
            var covered = ArrayPool<byte>.Shared.Rent(text.Length);
            try {
                covered.AsSpan(0, text.Length).Clear();
                foreach (var value in supplied) {
                    // A hit that cannot reach past the coverage so far changes nothing, so the search skips
                    // to the first start that could; and each hit costs its own length once, not per offset.
                    var filled = 0;
                    for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = Search(at)) {
                        var end = at + value.Length;
                        var from = Math.Max(at, filled);
                        covered.AsSpan(from, end - from).Fill(1);
                        filled = end;
                    }

                    int Search(int found) => text.IndexOf(value, Math.Max(found + 1, filled - value.Length + 1), StringComparison.Ordinal);
                }
                var builder = new StringBuilder(text.Length);
                var index = 0;
                while (index < text.Length) {
                    if (covered[index] == 0) {
                        builder.Append(text[index++]);
                        continue;
                    }
                    while (index < text.Length && covered[index] != 0) index++;
                    builder.Append(SuppliedValueMarker);
                    replaced++;
                }
                return builder.ToString();
            } finally {
                ArrayPool<byte>.Shared.Return(covered);
            }
        }

        return replaced;
    }
}
