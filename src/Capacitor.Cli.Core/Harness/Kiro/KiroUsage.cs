using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Harness.Kiro;

/// <summary>
/// Reads Kiro CLI's per-turn usage from a session's <c>{id}.json</c>, which the <c>.jsonl</c> transcript lacks.
/// Each <c>user_turn_metadatas[]</c> entry carries billed <c>metering_usage[]</c> credits, an end-of-turn
/// <c>context_usage_percentage</c> and token counts Kiro writes as 0 (upstream aws#2397), keyed here by the turn's
/// final message id, its reply. The reply carries the context fill and any non-zero token counts in
/// <c>_kcap_usage</c>; the credits go on a <c>KiroUsageBackfilled</c> line keyed by the same id, from import and
/// recorder alike, so the server counts them once.
/// </summary>
public static class KiroUsage {
    public readonly record struct TurnUsage(
        double  Credits,
        double? ContextPct,
        long?   InputTokens  = null,
        long?   OutputTokens = null,
        string? Model        = null);

    /// <summary>
    /// Builds <c>anchor message_id → usage</c> from the metadata JSON. The anchor
    /// is the turn's last <c>message_ids[]</c> entry. Empty on absent/malformed
    /// metadata or when a turn has neither credits nor a context percentage.
    /// </summary>
    public static IReadOnlyDictionary<string, TurnUsage> AnchorMap(string? metadataJson) {
        var map = new Dictionary<string, TurnUsage>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(metadataJson)) return map;

        try {
            var root = JsonNode.Parse(metadataJson);
            if (root?["session_state"]?["conversation_metadata"]?["user_turn_metadatas"] is not JsonArray turns) return map;

            // Session-level model id (e.g. "minimax-m2.5", "auto"). Rides alongside the
            // token counts so the server can stamp a canonical $usage with a model —
            // AccumulateTokens drops entries with no model (HasModel guard).
            // Defensive read: GetValue<string>() throws if model_id is present but not a
            // JSON string, and this whole method is one best-effort try/catch — a bad
            // optional field must not abort the map and drop credits/context% enrichment.
            var sessionModel = root?["session_state"]?["rts_model_state"]?["model_info"]?["model_id"]
                is JsonValue mv && mv.TryGetValue<string>(out var sm) ? sm : null;

            foreach (var t in turns) {
                if (t?["message_ids"] is not JsonArray mids || mids.Count == 0) continue;
                if (mids[^1]?.GetValue<string>() is not { Length: > 0 } anchor) continue;

                double credits = 0;
                var hasCredits = false;
                if (t["metering_usage"] is JsonArray metering) {
                    foreach (var m in metering) {
                        if (m?["unit"]?.GetValue<string>() == "credit"
                         && m["value"] is JsonValue v && v.TryGetValue<double>(out var d)) {
                            credits += d;
                            hasCredits = true;
                        }
                    }
                }

                double? ctx = t["context_usage_percentage"] is JsonValue c && c.TryGetValue<double>(out var cp) ? cp : null;

                // Token-count hedge: Kiro persists these as 0 today (upstream
                // aws#2397 — the CLI discards the API's TokenUsage). Carry them ONLY when
                // non-zero, so the hedge stays dormant now and lights up automatically if
                // a future kiro-cli release starts populating them.
                var inTok     = Tokens(t, "input_token_count");
                var outTok    = Tokens(t, "output_token_count");
                var hasTokens = inTok is not null || outTok is not null;

                if (hasCredits || ctx is not null || hasTokens)
                    map[anchor] = new TurnUsage(
                        hasCredits ? credits : 0, ctx,
                        inTok, outTok,
                        hasTokens ? sessionModel : null);
            }
        } catch {
            // Malformed metadata — usage is best-effort enrichment, never fatal.
        }

        return map;

        // Reads a per-turn token counter, returning null for absent/non-positive
        // values so a 0 (Kiro's value today) never flows through as a real count.
        static long? Tokens(JsonNode? turn, string prop) =>
            turn?[prop] is JsonValue v && v.TryGetValue<long>(out var n) && n > 0 ? n : null;
    }

    /// <summary>
    /// Returns <paramref name="line"/> with a <c>data._kcap_usage</c> object
    /// added when it is an <c>AssistantMessage</c> whose <c>message_id</c> is a
    /// turn anchor; otherwise returns it unchanged. A live recorder sends the turn's credits on its backfill line
    /// instead, so it leaves them off with <paramref name="withCredits"/>.
    /// </summary>
    public static string EnrichLine(string line, IReadOnlyDictionary<string, TurnUsage> anchors, bool withCredits = true) {
        if (anchors.Count == 0) return line;

        try {
            if (JsonNode.Parse(line) is not JsonObject root) return line;
            if (root["kind"]?.GetValue<string>() != "AssistantMessage") return line;
            if (root["data"] is not JsonObject data) return line;
            if (data["message_id"]?.GetValue<string>() is not { } mid || !anchors.TryGetValue(mid, out var u)) return line;

            // bool/int/double/long/string assign to JsonObject is AOT-reflection-free,
            // so no JsonNode.Parse dance. Credits/context% are doubles; token counts are
            // longs and only present when non-zero (hedge); model rides with them.
            var usage = new JsonObject();
            if (withCredits)                      usage["credits"]                  = u.Credits;
            if (u.ContextPct is { } pct)          usage["context_usage_percentage"] = pct;
            if (u.InputTokens is { } inTok)       usage["input_token_count"]        = inTok;
            if (u.OutputTokens is { } outTok)     usage["output_token_count"]       = outTok;
            if (u.Model is { Length: > 0 } model) usage["model"]                    = model;
            data["_kcap_usage"] = usage;

            return root.ToJsonString();
        } catch {
            return line;
        }
    }

    /// <summary>Line numbers for backfill lines, clear of real lines and of the other harnesses' bands; the server
    /// keeps every number at or above its synthetic floor out of the session's line watermark.</summary>
    public const int BackfillLineBase = 2_000_000_000;

    /// <summary>The line the server stores as a turn's <c>KiroUsageBackfilled</c>, keyed by its anchor.</summary>
    public static string BackfillLine(string anchor, double credits, double? contextPct) {
        var data = new JsonObject {
            ["message_id"] = anchor,
            ["credits"]    = credits,
        };
        if (contextPct is { } pct) data["context_usage_percentage"] = pct;

        return new JsonObject { ["kind"] = "KiroUsageBackfilled", ["data"] = data }.ToJsonString();
    }

    /// <summary>A turn's backfill line number: its position among the anchors, as a live recorder numbers it.</summary>
    public static int BackfillLineNumber(int anchorPosition) => checked(BackfillLineBase + anchorPosition);

    /// <summary>
    /// What an import sends, numbered: the transcript with each reply's context fill and no credits, and before each
    /// reply at or after <paramref name="startLine"/> its turn's backfill line. A turn's credits ride only its
    /// backfill, which a live recorder sends on the same id, so a session imported while it is recorded counts them
    /// once. Backfill numbers never move the server's watermark, so a retry resuming before a reply sends its backfill
    /// again rather than losing it. A turn whose reply the server already holds gets none: an earlier import may have
    /// stamped its credits there.
    /// </summary>
    public static IReadOnlyList<(string Line, int Number)> ImportLines(
            IReadOnlyList<string> lines, IReadOnlyDictionary<string, TurnUsage> anchors, int startLine) {
        var positions = anchors.Keys.Select((anchor, i) => (anchor, i)).ToDictionary(x => x.anchor, x => x.i, StringComparer.Ordinal);
        var rows      = new List<(string, int)>(lines.Count + anchors.Count);
        var sent      = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < lines.Count; i++) {
            var line = lines[i];
            if (i >= startLine && ReplyId(line) is { } id && anchors.TryGetValue(id, out var usage) && sent.Add(id)
             && usage is not { Credits: 0, ContextPct: null })
                rows.Add((BackfillLine(id, usage.Credits, usage.ContextPct), BackfillLineNumber(positions[id])));

            rows.Add((string.IsNullOrWhiteSpace(line) ? line : EnrichLine(line, anchors, withCredits: false), i));
        }

        return rows;
    }

    static string? ReplyId(string line) {
        if (string.IsNullOrWhiteSpace(line)) return null;

        try {
            return JsonNode.Parse(line) is JsonObject root && root["kind"]?.GetValue<string>() == "AssistantMessage"
                ? root["data"]?["message_id"]?.GetValue<string>()
                : null;
        } catch {
            return null;
        }
    }
}
