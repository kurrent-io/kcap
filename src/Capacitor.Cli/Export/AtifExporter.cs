using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Models.Transcripts.Harness.Pi;

namespace Capacitor.Cli.Export;

internal static class AtifExporter {
    public static JsonObject Convert(string sessionId, JsonObject metadata, JsonArray events, string? agentId = null, bool includeResultEventNumber = false) {
        var steps = new JsonArray();
        // A provider may number calls within each message, so an id can return once its result has arrived.
        // The export must still give every call its own tool_call_id, so a repeated id is suffixed.
        var calls = new Dictionary<string, (JsonObject Step, string CallId)>(StringComparer.Ordinal);
        var exportedIds = new HashSet<string>(StringComparer.Ordinal);
        // Each id resumes its own suffix count, so a session that reuses one id pays one candidate per call.
        var nextSuffix = new Dictionary<string, int>(StringComparer.Ordinal);
        string CallIdFor(string recordedId) {
            if (exportedIds.Add(recordedId)) {
                nextSuffix[recordedId] = 2;
                return recordedId;
            }
            for (var suffix = nextSuffix.GetValueOrDefault(recordedId, 2); ; suffix++) {
                var candidate = string.Concat(recordedId, "#", suffix.ToString(CultureInfo.InvariantCulture));
                if (!exportedIds.Add(candidate)) continue;
                nextSuffix[recordedId] = suffix + 1;
                return candidate;
            }
        }
        // The spelling a user passes back in; an opaque vendor id is not a GUID and stays as recorded.
        var session = SessionIds.Display(sessionId);
        var kcap = new JsonObject { ["session_id"] = session };
        if (Text(metadata, "title") is { Length: > 0 } title) kcap["title"] = title;
        var repo = new JsonObject();
        Copy(metadata, repo, "repo_owner", "owner");
        Copy(metadata, repo, "repo_name", "name");
        Copy(metadata, repo, "repo_branch", "branch");
        kcap["repo"] = repo;
        var pr = new JsonObject();
        Copy(metadata, pr, "pr_number", "number");
        Copy(metadata, pr, "pr_url", "url");
        if (pr.Count > 0) kcap["pr"] = pr;
        var omitted = new SortedDictionary<string, int>(StringComparer.Ordinal);
        string? harnessVersion = null;
        foreach (var node in events) {
            var evt = node as JsonObject ?? throw new JsonException("Invalid event.");
            var type = Text(evt, "event_type") ?? throw new JsonException("Missing event type.");
            var body = (evt["payload"] ?? evt["data"]) as JsonObject ?? throw new JsonException($"Missing payload for {type}.");
            if (type == "SessionStarted" && body["extensions"]?["claude_code"] is JsonObject claude) {
                harnessVersion ??= Text(claude, "version");
            }
            if (type == "SessionStarted" && body["extensions"]?["codex"] is JsonObject codex) {
                harnessVersion ??= Text(codex, "cli_version");
                if (codex["git"] is JsonObject git && repo["start_sha"] is null) {
                    Copy(git, repo, "commit_hash", "start_sha");
                    Copy(git, repo, "repository_url", "url");
                    Copy(git, repo, "branch", "start_branch");
                    repo["start_source"] = "codex.session_meta";
                }
            }
            // The export omits SessionStarted, so a Pi child session's link to its parent is lifted here.
            if (type == "SessionStarted" && body["extensions"]?["pi"] is JsonObject pi
             && Text(pi, "parent_session") is { } parentFile && PiSessionFile.SessionIdOf(parentFile) is { } parentId)
                kcap["parent_session_id"] ??= parentId;
            if (type == "RepositoryDetected") {
                if (repo["url"] is null && Text(body, "owner") == Text(repo, "owner") && Text(body, "repo_name") == Text(repo, "name"))
                    Copy(body, repo, "remote_url", "url");
            }
            if (type == "CodexUsageBackfilled") {
                var backfills = kcap["unattributed_usage_backfills"] as JsonArray;
                if (backfills is null) kcap["unattributed_usage_backfills"] = backfills = new JsonArray();
                backfills.Add(body.DeepClone());
            }
            if (type == "ToolResultReceived") {
                var id = Text(body, "call_id") ?? throw new JsonException("Tool result has no call id.");
                if (!calls.Remove(id, out var call)) throw new JsonException($"Tool result has no preceding call: {id}.");
                var callStep = call.Step;
                var observation = callStep["observation"] as JsonObject;
                if (observation is null) callStep["observation"] = observation = new JsonObject { ["results"] = new JsonArray() };
                var result = new JsonObject {
                    ["source_call_id"] = call.CallId,
                    ["content"] = Text(body, "result") ?? "",
                    // ATIF already carries the call id and result text; the record adds only what has no field there.
                    ["extra"] = new JsonObject { ["kcap"] = Rest(body, call.CallId, "result") }
                };
                if (includeResultEventNumber && evt["event_number"] is { } resultEventNumber)
                    result["extra"]!["kcap"]!["event_number"] = resultEventNumber.DeepClone();
                if (AtifAction.Status(evt, body) is { } status) {
                    result["extra"]!["kcap"]!["status"] = status;
                    // The same recorded boolean, where an observation reader looks, not only under kcap.
                    if (status["is_error"] is JsonValue) result["extra"]!["is_error"] = status["is_error"]!.DeepClone();
                }
                ((JsonArray)observation["results"]!).Add((JsonNode)result);
                continue;
            }
            string? source = type switch {
                "UserMessageReceived" => "user",
                "AssistantTextGenerated" or "AssistantThinkingGenerated" or "AssistantToolCallsGenerated" => "agent",
                "ContextCompacted" => "system",
                _ => null
            };
            if (source is null) {
                omitted[type] = omitted.GetValueOrDefault(type) + 1;
                continue;
            }
            var step = new JsonObject {
                ["step_id"] = steps.Count + 1,
                ["source"] = source,
                ["message"] = type is "AssistantThinkingGenerated" or "AssistantToolCallsGenerated" ? "" : Text(body, "content") ?? Text(body, "summary") ?? "",
                ["extra"] = new JsonObject { ["kcap"] = new JsonObject {
                    ["event_type"] = type, ["event_number"] = evt["event_number"]?.DeepClone(),
                    ["extensions"] = body["extensions"]?.DeepClone()
                } }
            };
            var timestamp = Text(evt, "timestamp") ?? Text(body, "timestamp");
            if (timestamp is not null) {
                if (!DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                    throw new JsonException("Invalid event timestamp.");
                step["timestamp"] = parsed.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            }
            if (type == "AssistantThinkingGenerated") {
                if (body["encrypted"]?.GetValue<bool>() == true) {
                    step["extra"]!["kcap"]!["encrypted_reasoning_omitted"] = true;
                } else step["reasoning_content"] = Text(body, "content") ?? "";
            }
            if (type == "ContextCompacted") step["extra"]!["context_management"] = body.DeepClone();
            if (type == "AssistantToolCallsGenerated") {
                if (body["tool_calls"] is not JsonArray toolCalls) throw new JsonException("Missing tool calls.");
                var mapped = new JsonArray();
                foreach (var callNode in toolCalls) {
                    var call = callNode as JsonObject ?? throw new JsonException("Invalid tool call.");
                    var id = Text(call, "call_id") ?? throw new JsonException("Missing tool call id.");
                    if (calls.ContainsKey(id)) throw new JsonException($"Duplicate tool call id: {id}.");
                    var callId = CallIdFor(id);
                    calls[id] = (step, callId);
                    mapped.Add((JsonNode)new JsonObject {
                        ["tool_call_id"] = callId,
                        ["function_name"] = Text(call, "tool_name") ?? throw new JsonException("Missing tool name."),
                        ["arguments"] = call["arguments"]?.DeepClone() ?? new JsonObject(),
                        ["extra"] = new JsonObject { ["kcap"] = Rest(call, callId, "tool_name", "arguments") }
                    });
                    if (mapped[^1]!["arguments"] is not JsonObject) throw new JsonException("Tool arguments must be an object.");
                    if (AtifAction.ForCall(call) is { } action) mapped[^1]!["extra"]!["kcap"]!["action"] = action;
                }
                step["tool_calls"] = mapped;
            }
            if (source == "agent" && evt["usage"] is JsonObject usage && evt["usage_is_echo"]?.GetValue<bool>() != true) {
                var metrics = new JsonObject();
                // Canonical total includes cached input across vendors; input alone does not.
                var total = Count(usage, "total_tokens");
                var output = Count(usage, "output_tokens");
                if (total >= output) metrics["prompt_tokens"] = total - output;
                if (output is not null) metrics["completion_tokens"] = output;
                if (Count(usage, "cached_input_tokens") is { } cached) metrics["cached_tokens"] = cached;
                metrics["extra"] = new JsonObject { ["kcap_usage"] = UsageEcho(usage), ["cache_creation_input_tokens"] = evt["cache_creation_tokens"]?.DeepClone() };
                step["metrics"] = metrics;
                Copy(usage, step, "model", "model_name");
            }
            steps.Add((JsonNode)step);
        }
        if (steps.Count == 0) throw new JsonException("Session has no exportable conversation events.");
        var omittedNode = new JsonObject();
        foreach (var (type, count) in omitted) omittedNode[type] = count;
        kcap["omitted_event_types"] = omittedNode;
        kcap["repository_snapshot_available"] = repo["start_sha"] is not null;
        var agent = new JsonObject { ["name"] = AgentName(metadata), ["version"] = harnessVersion ?? "unknown" };
        Copy(metadata, agent, "model", "model_name");
        return new JsonObject {
            ["schema_version"] = "ATIF-v1.7", ["session_id"] = session,
            ["trajectory_id"] = agentId is null ? session : $"{session}:{agentId}",
            ["agent"] = agent, ["steps"] = steps,
            ["final_metrics"] = new JsonObject { ["total_steps"] = steps.Count },
            ["notes"] = "Canonical event boundaries are preserved; they are not guaranteed to be LLM inference boundaries. Unrecorded harness versions and repository snapshots are unknown. Non-conversation event counts are in extra.kcap. Deferred usage lacking event-id correlation is preserved in extra.kcap.unattributed_usage_backfills, outside step metrics.",
            ["extra"] = new JsonObject { ["kcap"] = kcap }
        };
    }

    /// The usage message's own count fields. proto3 JSON writes an int64 as a string, so echoed verbatim a
    /// count is digit text under a name the export's secret redaction reads as a credential.
    static readonly HashSet<string> UsageCountKeys = new(StringComparer.Ordinal) {
        "input_tokens", "output_tokens", "total_tokens", "cached_input_tokens", "reasoning_tokens"
    };

    static JsonObject UsageEcho(JsonObject usage) {
        var echo = new JsonObject();
        foreach (var (name, value) in usage)
            echo[name] = UsageCountKeys.Contains(name) && Count(usage, name) is { } count ? count : value?.DeepClone();
        return echo;
    }

    /// The harness's own name, for a vendor id the server recorded. An id this build does not know is
    /// written as recorded, since there is no better name for it.
    static string AgentName(JsonObject metadata) => Text(metadata, "vendor") switch {
        null => "unknown",
        { } vendor => HarnessId.From(vendor) is { } id ? HarnessRegistry.LabelOf(id) : vendor,
    };

    /// The recorded object without the keys the ATIF fields beside it already carry. The recorded call id
    /// stays when the export suffixed it, as it is then the only place the original survives.
    static JsonObject Rest(JsonObject recorded, string exportedCallId, params string[] written) {
        var copy = (JsonObject)recorded.DeepClone();
        foreach (var key in written) copy.Remove(key);
        if (Text(recorded, "call_id") == exportedCallId) copy.Remove("call_id");
        return copy;
    }

    internal static string? Text(JsonObject obj, string key) => obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    static long? Count(JsonObject obj, string key) => obj[key] is JsonValue value
        ? value.TryGetValue<long>(out var count) ? count : value.TryGetValue<string>(out var text) && long.TryParse(text, out count) ? count : null
        : null;
    static void Copy(JsonObject source, JsonObject target, string from, string to) {
        if (source[from] is { } value) target[to] = value.DeepClone();
    }
}
