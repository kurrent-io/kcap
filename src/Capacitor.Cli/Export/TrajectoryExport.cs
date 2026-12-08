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

    /// Values that name a tool call or a child stream. A reference masked into another id breaks the file,
    /// so these take the operator's exact text where the session and trajectory ids may take any spelling.
    static readonly HashSet<string> OpaqueIdKeys = new(StringComparer.Ordinal) {
        "tool_call_id", "source_call_id", "excluded_subagent_ids"
    };

    internal static void Redact(JsonNode root, IReadOnlyList<string> values) {
        var protocol = new HashSet<(JsonObject, string)>();
        // Exporter-written keys that are only a location: their name stays, the recorded value still gets redacted.
        var written = new HashSet<(JsonObject, string)>();
        // A session id has several spellings and the file writes the dashed one, so a list made against any
        // spelling of this session still hides it. A property name keeps only the text the operator wrote,
        // since a generated spelling could collide with a key that is already recorded.
        var session = root is JsonObject trajectory ? AtifExporter.Text(trajectory, "session_id") : null;
        // A reference is compared by other references, so it takes the operator's text only: a generated
        // spelling could collapse two recorded ids into one masked id.
        var listed = values.Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
        var supplied = listed.SelectMany(value => IsThisSession(value) ? Spellings(value) : [value])
            .Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
        // A child trajectory id is the session id, a colon, then an id this build never interprets: only
        // the session part takes the spellings, so two siblings stay two ids.
        var sessionOnly = listed.Where(IsThisSession).SelectMany(Spellings)
            .Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
        var trajectoryNeedles = sessionOnly.Select(value => value + ":").OrderByDescending(value => value.Length)
            .Concat(sessionOnly).Concat(listed).Distinct(StringComparer.Ordinal)
            .OrderByDescending(value => value.Length).ToArray();
        if (root is JsonObject top) KeepProtocol(top);
        RedactNode(root, false, supplied);

        void KeepProtocol(JsonObject trajectory) {
            protocol.Add((trajectory, "schema_version"));
            if (trajectory["steps"] is JsonArray steps)
                foreach (var step in steps.OfType<JsonObject>()) protocol.Add((step, "source"));
            if (trajectory["extra"]?["kcap"] is JsonObject kcap) written.Add((kcap, "title"));
            if (trajectory["subagent_trajectories"] is JsonArray children)
                foreach (var child in children.OfType<JsonObject>()) KeepProtocol(child);
        }

        void RedactNode(JsonNode current, bool inSecret, IReadOnlyList<string> needles) {
            if (current is JsonObject obj) {
                // Secrecy is judged on the recorded name, before a literal replacement can hide it.
                foreach (var (original, key) in RenameKeys(obj)) {
                    if (protocol.Contains((obj, key))) continue;
                    var secret = inSecret || SecretRedactor.IsSecretKey(original);
                    // Only a trajectory root carries the exporter's identity fields; a recorded argument of
                    // the same name is customer text and takes the operator's values as written.
                    var keyed = OpaqueIdKeys.Contains(original) ? listed
                        : original == "trajectory_id" && obj["steps"] is not null ? trajectoryNeedles
                        : supplied;
                    if (obj[key] is JsonValue value && value.TryGetValue<string>(out var text)) obj[key] = RedactText(text, secret, keyed);
                    else if (obj[key] is { } child) RedactNode(child, secret, keyed);
                }
            } else if (current is JsonArray array) {
                for (var i = 0; i < array.Count; i++) {
                    if (array[i] is JsonValue value && value.TryGetValue<string>(out var text)) array[i] = RedactText(text, inSecret, needles);
                    else if (array[i] is { } child) RedactNode(child, inSecret, needles);
                }
            }
        }

        (string Original, string Key)[] RenameKeys(JsonObject obj) {
            var renamed = obj.Select(pair => (Original: pair.Key, Key: StructuralKeys.Contains(pair.Key) || written.Contains((obj, pair.Key)) ? pair.Key : Replace(pair.Key, listed), pair.Value)).ToArray();
            if (renamed.All(pair => pair.Key == pair.Original)) return [.. renamed.Select(pair => (pair.Original, pair.Key))];
            if (renamed.Select(pair => pair.Key).Distinct(StringComparer.Ordinal).Count() != renamed.Length)
                throw new JsonException("Redaction made two recorded property names identical; the export was not written.");
            obj.Clear();
            foreach (var (_, key, value) in renamed) obj[key] = value;
            return [.. renamed.Select(pair => (pair.Original, pair.Key))];
        }

        // Automatic masking decides on the recorded text, so a listed value that is a credential's own label
        // cannot hide the credential behind it. Where a listed value and a credential cover overlapping
        // text, neither survives a replacement of its own, so both ranges are masked over the recorded text.
        string RedactText(string text, bool secret, IReadOnlyList<string> needles) {
            var masked = SecretRedactor.RedactValue(text, secret) ?? text;
            if (masked == text || secret) return Replace(masked, needles);
            var listedSpans = Occurrences(text, needles);
            if (listedSpans.Count == 0) return masked;
            var secretSpans = SecretRedactor.SecretSpans(text);
            if (!listedSpans.Any(covered => secretSpans.Any(secretSpan => Overlaps(covered, secretSpan))))
                return Replace(masked, needles);
            // Masking one credential can expose the boundary a later rule needs, so the fallback keeps
            // masking over its own output until it stops finding anything, as the sequential pass would.
            var fallback = Mask(text, listedSpans, secretSpans);
            for (var pass = 0; pass < 8; pass++) {
                var exposed = SecretRedactor.SecretSpans(fallback);
                if (exposed.Count == 0) break;
                fallback = Mask(fallback, [], exposed);
            }
            return fallback;
        }

        static bool Overlaps((int Start, int Length) left, (int Start, int Length) right) =>
            left.Start < right.Start + right.Length && right.Start < left.Start + left.Length;

        static string Replace(string text, IReadOnlyList<string> needles) {
            foreach (var needle in needles) text = text.Replace(needle, "[REDACTED]", StringComparison.Ordinal);
            return text;
        }

        static string Mask(string text, IReadOnlyList<(int Start, int Length)> listedSpans,
                           IReadOnlyList<(int Start, int Length)> secretSpans) {
            var ranges = listedSpans.Concat(secretSpans).OrderBy(span => span.Start).ThenByDescending(span => span.Length).ToArray();
            var builder = new System.Text.StringBuilder(text.Length);
            var copied = 0;
            foreach (var span in ranges) {
                if (span.Start < copied) {
                    // A range that starts inside one already masked still covers text beyond it.
                    copied = Math.Max(copied, span.Start + span.Length);
                    continue;
                }
                builder.Append(text, copied, span.Start - copied).Append("[REDACTED]");
                copied = span.Start + span.Length;
            }
            return builder.Append(text, copied, text.Length - copied).ToString();
        }

        // Every occurrence of every listed value. Spans may overlap each other, which Mask merges.
        static List<(int Start, int Length)> Occurrences(string text, IReadOnlyList<string> needles) {
            var spans = new List<(int Start, int Length)>();
            foreach (var needle in needles) {
                var at = 0;
                while (at <= text.Length - needle.Length) {
                    var found = text.IndexOf(needle, at, StringComparison.Ordinal);
                    if (found < 0) break;
                    spans.Add((found, needle.Length));
                    at = found + needle.Length;
                }
            }
            return spans;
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
