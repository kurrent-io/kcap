using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Models.Transcripts.Harness.Antigravity;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

/// <summary>
/// Folds the engine's <c>StreamAgentStateUpdates</c> frames into the transcript envelopes the <c>agy</c> runtime
/// emits. A step is emitted once, when it first reaches a terminal status, under the type it ends with: a command
/// that is still running reads as a generic step and only becomes <c>RUN_COMMAND</c> when it finishes.
/// <para>Total over any JSON: the app updates itself with no version floor, so a shape this code never saw costs only
/// the step or usage entry it is in, and is logged once per translator.</para>
/// </summary>
internal sealed class EngineStepTranslator(string? model, string? cwd = null, ILogger? logger = null) {
    const string Prefix = "CORTEX_STEP_";

    readonly HashSet<uint>                   _emitted   = [];
    readonly HashSet<string>                 _usageSeen = [];
    readonly List<string>                    _openCalls = [];
    readonly HashSet<string>                 _settled   = [];
    readonly SortedDictionary<uint, PendingPermission> _pending = [];

    public IReadOnlyList<PendingPermission> PendingPermissions => [.. _pending.Values];

    public string? RunStatus { get; private set; }

    bool _reportedShape;

    uint _historyEnd;

    /// <summary>Whether the reopened trajectory had a step still in progress, or a call with no step answering it:
    /// work the restart cut off, which the engine starts no turn on.</summary>
    public bool HistoryHadWorkInFlight { get; private set; }

    /// <summary>
    /// Settles every call that has no result yet as interrupted, for a turn ended by a cancel; a result the engine
    /// reports for one of them later is dropped.
    /// <para>Only a cancel settles calls: a command the engine moved to the background stays open past an ordinary
    /// turn end and reports its result later, while the cancel also kills background tasks, earlier turns' too.</para>
    /// </summary>
    public IReadOnlyList<AcpEventEnvelope> SettleOpenCalls() {
        var settled = _openCalls.Select(Interrupted).ToList();
        _settled.UnionWith(_openCalls);
        _openCalls.Clear();

        return settled;
    }

    static AcpEventEnvelope Interrupted(string id) =>
        new(Kind: AcpEventKind.ToolResult, ToolCallId: id, ToolResult: AntigravityStepAccumulator.InterruptedResult, ToolIsError: true);

    public IReadOnlyList<AcpEventEnvelope> Apply(JsonElement update) => Apply(update, interrupting: false);

    /// <summary>
    /// Takes a resumed cascade's <c>GetCascadeTrajectory</c> reply as the conversation so far, which the server already
    /// holds. No step below its length is emitted, whatever status it reaches later, so a call the restart cut off is
    /// never answered a second time; none of its usage is emitted either.
    /// </summary>
    public void MarkHistory(JsonElement reply) {
        if (reply.ValueKind != JsonValueKind.Object) {
            ReportShape("trajectory", null);
            return;
        }

        var trajectory = Obj(reply, "trajectory");
        var steps      = trajectory is { } t ? Arr(t, "steps") : null;
        var listed     = steps?.GetArrayLength() ?? 0;
        _historyEnd = (uint)Math.Clamp(Math.Max(Count(reply, "numTotalSteps"), listed), 0, uint.MaxValue);

        if (steps is { } all) HistoryHadWorkInFlight = WorkInFlight(all);

        if (trajectory is not { } tr || Arr(tr, "generatorMetadata") is not { } generators) return;

        foreach (var generator in generators.EnumerateArray())
            if (Str(Obj(generator, "chatModel", "usage"), "responseId") is { Length: > 0 } responseId) _usageSeen.Add(responseId);
    }

    /// <param name="interrupting">Whether the turn in flight is being cancelled by the user: the engine reports both
    /// that and a denied permission as a cancelled step, and only the first reads as an interrupt.</param>
    public IReadOnlyList<AcpEventEnvelope> Apply(JsonElement update, bool interrupting) {
        if (update.ValueKind != JsonValueKind.Object) {
            ReportShape("update", null);
            return [];
        }

        if (Str(update, "status") is { } status) RunStatus = status;

        if (!update.TryGetProperty("mainTrajectoryUpdate", out var main)) return [];
        if (main.ValueKind != JsonValueKind.Object) {
            ReportShape("mainTrajectoryUpdate", null);
            return [];
        }

        var envelopes = new List<AcpEventEnvelope>();
        if (main.TryGetProperty("stepsUpdate", out var steps)) ApplySteps(steps, interrupting, envelopes);
        if (main.TryGetProperty("generatorMetadatasUpdate", out var generators)) ApplyUsage(generators, envelopes);

        return envelopes;
    }

    void ApplySteps(JsonElement stepsUpdate, bool interrupting, List<AcpEventEnvelope> envelopes) {
        if (stepsUpdate.ValueKind != JsonValueKind.Object) {
            ReportShape("stepsUpdate", null);
            return;
        }

        // The engine leaves an empty list out, so a conversation with no steps yet sends an empty stepsUpdate.
        var hasIndices = stepsUpdate.TryGetProperty("indices", out var indices);
        var hasSteps   = stepsUpdate.TryGetProperty("steps", out var steps);

        if (hasIndices && indices.ValueKind != JsonValueKind.Array || hasSteps && steps.ValueKind != JsonValueKind.Array) {
            ReportShape("stepsUpdate", null);
            return;
        }

        if (!hasIndices || !hasSteps) return;

        var step = steps.EnumerateArray().GetEnumerator();
        foreach (var indexElement in indices.EnumerateArray()) {
            if (!step.MoveNext()) return;
            if (indexElement.ValueKind != JsonValueKind.Number || !indexElement.TryGetUInt32(out var index)) continue;

            var before = envelopes.Count;

            try {
                ApplyStep(index, step.Current, interrupting, envelopes);
            } catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException or IndexOutOfRangeException) {
                envelopes.RemoveRange(before, envelopes.Count - before);
                ReportShape($"step {index}", ex);
            }
        }
    }

    void ApplyStep(uint index, JsonElement step, bool interrupting, List<AcpEventEnvelope> envelopes) {
        // A prompt in the reopened conversation was asked of an engine that has since restarted, so it is not
        // answered: the reopened cascade is not running, and its turn is reported as lost work instead.
        if (index < _historyEnd) return;

        var status = Str(step, "status");
        if (status == Prefix + "STATUS_WAITING") {
            TrackPermission(index, step);
            return;
        }

        _pending.Remove(index);
        if (status is not (Prefix + "STATUS_DONE" or Prefix + "STATUS_ERROR" or Prefix + "STATUS_CANCELED")) return;
        if (_emitted.Contains(index)) return;

        var before = envelopes.Count;
        var canceled = status == Prefix + "STATUS_CANCELED";
        Emit(step, status == Prefix + "STATUS_ERROR", canceled, canceled && interrupting, envelopes);
        if (envelopes.Count > before) _emitted.Add(index);
    }

    static bool WorkInFlight(JsonElement steps) {
        var called   = new HashSet<string>(StringComparer.Ordinal);
        var answered = new HashSet<string>(StringComparer.Ordinal);

        foreach (var step in steps.EnumerateArray()) {
            if (Str(step, "status") is not (Prefix + "STATUS_DONE" or Prefix + "STATUS_ERROR" or Prefix + "STATUS_CANCELED")) return true;

            if (Str(Obj(step, "metadata", "toolCall"), "id") is { } answer) answered.Add(answer);

            if (Arr(Obj(step, "plannerResponse") ?? default, "toolCalls") is { } calls)
                foreach (var call in calls.EnumerateArray())
                    if (Str(call, "id") is { } id) called.Add(id);
        }

        return !called.IsSubsetOf(answered);
    }

    void ReportShape(string where, Exception? ex) {
        if (_reportedShape) return;

        _reportedShape = true;
        logger?.LogWarning(ex, "Antigravity engine: skipped an update part of an unexpected shape ({Where}); later ones are skipped silently.", where);
    }

    void TrackPermission(uint index, JsonElement step) {
        if (Obj(step, "requestedInteraction", "permission", "resource") is not { } resource) return;

        _pending[index] = new PendingPermission(index, Str(resource, "action") ?? "", Str(resource, "target") ?? "");
    }

    void Emit(JsonElement step, bool errored, bool canceled, bool interrupted, List<AcpEventEnvelope> envelopes) {
        var type = Str(step, "type")?.Replace(Prefix + "TYPE_", "");
        switch (type) {
            case "PLANNER_RESPONSE":
                Planner(step, envelopes);
                break;
            case "ERROR_MESSAGE":
                if ((Obj(step, "errorMessage", "error") ?? Obj(step, "error")) is { } error
                 && Str(error, "userErrorMessage") is { Length: > 0 } message)
                    envelopes.Add(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: message));
                break;
            case null or "USER_INPUT":
                break;
            default:
                ToolResult(step, type, errored, canceled, interrupted, envelopes);
                break;
        }
    }

    void Planner(JsonElement step, List<AcpEventEnvelope> envelopes) {
        if (Obj(step, "plannerResponse") is not { } planner) return;

        if (Str(planner, "response") is { Length: > 0 } text)
            envelopes.Add(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: text));

        if (Arr(planner, "toolCalls") is not { } calls) return;

        foreach (var call in calls.EnumerateArray()) {
            if (Str(call, "name") is not { } name) continue;

            var (translated, input) = AntigravityToolNames.Translate(name, Str(call, "argumentsJson"));
            var id = Str(call, "id");
            if (id is not null && !_openCalls.Contains(id)) _openCalls.Add(id);

            envelopes.Add(new AcpEventEnvelope(
                Kind: AcpEventKind.ToolCall,
                ToolCallId: id,
                ToolName: translated,
                ToolInputJson: input));
        }
    }

    void ToolResult(JsonElement step, string type, bool errored, bool canceled, bool interrupted, List<AcpEventEnvelope> envelopes) {
        if (Obj(step, "metadata", "toolCall") is not { } call || Str(call, "id") is not { } id) return;

        if (_settled.Contains(id)) return;

        _openCalls.Remove(id);

        if (interrupted) {
            envelopes.Add(Interrupted(id));
            return;
        }

        // A canceled edit was never made, whatever text the step carries.
        var text = canceled && type == "CODE_ACTION" ? CodeChangeNotApplied
                 : NonEmpty(ResultText(step, type))
                ?? ErrorText(step)
                ?? (!errored && type == "CODE_ACTION" ? CodeActionSummary(Obj(step, "codeAction")) : null);
        text = WithoutTimestampHeader(text ?? "");

        var failed = errored || (type == "RUN_COMMAND" && Obj(step, "runCommand") is { } run && Count(run, "exitCode") != 0);

        envelopes.Add(new AcpEventEnvelope(Kind: AcpEventKind.ToolResult, ToolCallId: id, ToolResult: text, ToolIsError: failed));
    }

    // Only commands and file views have a captured payload shape; any other tool type is searched for the usual text keys.
    static string? ResultText(JsonElement step, string type) =>
        type switch {
            "RUN_COMMAND" => Str(Obj(step, "runCommand", "combinedOutput"), "full"),
            "VIEW_FILE"   => Str(Obj(step, "viewFile"), "content"),
            _             => FirstText(Obj(step, ToCamel(type))),
        };

    static string? ErrorText(JsonElement step) =>
        Obj(step, "error") is { } error
            ? NonEmpty(Str(error, "userErrorMessage")) ?? NonEmpty(Str(error, "shortError")) ?? NonEmpty(Str(error, "fullError"))
            : null;

    const string CodeChangeNotApplied = "The code change was not applied";

    /// <summary>A file write carries no text, only the file and its diff counts.</summary>
    string CodeActionSummary(JsonElement? action) {
        var edit    = Obj(action, "actionResult", "edit");
        var created = edit is { } e && e.TryGetProperty("createFile", out var c) && c.ValueKind == JsonValueKind.True
                   || Obj(action, "actionSpec", "createFile") is not null;
        var uri     = Str(edit, "absoluteUri") ?? Str(Obj(action, "actionSpec", "createFile", "path"), "absoluteUri");

        if (DisplayPath(uri) is not { } file) return "Applied a code change";

        var stats     = Obj(action, "diffStats");
        var additions = stats is { } a ? Count(a, "additions") : 0;
        var deletions = stats is { } d ? Count(d, "deletions") : 0;

        return created ? $"Created {file} (+{additions})" : $"Edited {file} (+{additions} \u2212{deletions})";
    }

    /// <summary>Relative to the agent's directory when inside it, else the bare file name: never a host path outside it.</summary>
    string? DisplayPath(string? uri) {
        if (uri is null || !Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !parsed.IsFile) return null;

        var path = parsed.LocalPath;

        if (cwd is { Length: > 0 }) {
            var relative = Path.GetRelativePath(cwd, path);
            if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
                return relative.Replace(Path.DirectorySeparatorChar, '/');
        }

        return Path.GetFileName(path) is { Length: > 0 } name ? name : null;
    }

    static string? NonEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    static string ToCamel(string type) {
        var words = type.ToLowerInvariant().Split('_', StringSplitOptions.RemoveEmptyEntries);

        return words.Length == 0 ? "" : words[0] + string.Concat(words.Skip(1).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
    }

    static string? FirstText(JsonElement? payload) {
        if (payload is not { } p) return null;

        foreach (var key in (string[])["resultString", "output", "content", "result"])
            if (Str(p, key) is { Length: > 0 } text) return text;

        return null;
    }

    // The engine opens a result with "Created At:" / "Completed At:" lines, which agy's output drops too.
    static string WithoutTimestampHeader(string output) {
        var rest = output.AsSpan();
        while (rest.StartsWith("Created At:") || rest.StartsWith("Completed At:")) {
            var newline = rest.IndexOf('\n');
            rest = newline < 0 ? [] : rest[(newline + 1)..];
        }

        return rest.Length == output.Length ? output : rest.ToString();
    }

    void ApplyUsage(JsonElement generatorsUpdate, List<AcpEventEnvelope> envelopes) {
        if (generatorsUpdate.ValueKind != JsonValueKind.Object || !generatorsUpdate.TryGetProperty("generatorMetadatas", out _)) return;

        if (Arr(generatorsUpdate, "generatorMetadatas") is not { } generators) {
            ReportShape("generatorMetadatas", null);
            return;
        }

        // One entry that fails to decode is skipped on its own, so the frame's steps and the other entries still count.
        foreach (var generator in generators.EnumerateArray()) {
            try {
                if (Obj(generator, "chatModel") is not { } chat || Obj(chat, "usage") is not { } usage) continue;
                if (Str(usage, "responseId") is not { Length: > 0 } responseId || !_usageSeen.Add(responseId)) continue;

                envelopes.AddRange(AntigravityUsage.Envelopes(
                    model, Count(usage, "inputTokens"), Count(usage, "cacheReadTokens"),
                    Count(usage, "outputTokens"), Count(usage, "thinkingOutputTokens")));
            } catch (InvalidOperationException ex) {
                ReportShape("generatorMetadatas", ex);
            }
        }
    }

    // The engine serializes 64-bit counters as strings.
    static long Count(JsonElement o, string key) {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(key, out var v)) return 0;

        return v.ValueKind switch {
            JsonValueKind.Number => v.TryGetInt64(out var n) ? n : 0,
            JsonValueKind.String => long.TryParse(v.GetString(), out var parsed) ? parsed : 0,
            _                    => 0,
        };
    }

    static JsonElement? Arr(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array ? v : null;

    static string? Str(JsonElement? o, string key) =>
        o is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static JsonElement? Obj(JsonElement? o, params string[] path) {
        var current = o;
        foreach (var key in path) {
            if (current is not { ValueKind: JsonValueKind.Object } e || !e.TryGetProperty(key, out var next) || next.ValueKind != JsonValueKind.Object)
                return null;
            current = next;
        }

        return current;
    }
}
