using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Capacitor.Cli.Commands;

/// <summary>
/// <c>list_turns</c>: one page of a session's turn outline from <c>/api/sessions/{id}/turns</c>, wrapped with the
/// outline's length. The route's body is a bare array and the length rides in <see cref="TotalCountHeader"/>; a server
/// without the header ignored the paging parameters and sent every turn, so the page is cut here instead. A long
/// session's outline runs past what an agent can take in one result, which is why a page is the default.
/// </summary>
static class ListTurnsTool {
    internal const string Name             = "list_turns";
    internal const string TotalCountHeader = "X-Total-Count";
    internal const int    DefaultPageSize  = 10;
    internal const int    TextLimit        = 400;

    static readonly string[] ShortenedFields = ["user_prompt", "assistant_text", "plan"];

    internal readonly record struct Paging(int? Offset, int? Limit, int? Last) {
        /// <summary>Where the page starts in an outline of <paramref name="total"/> turns.</summary>
        internal int StartIn(int total) => Last is { } n ? Math.Max(0, total - n) : Math.Min(Offset ?? 0, total);
    }

    internal static McpTool Definition => new(
        Name,
        "List a past session's turns, a page at a time, with their prose summaries. A turn is one user message and the assistant's full response up to the next user message; only closed turns are listed, so a running session's turn in progress is not here (read its latest messages with get_session_transcript and from_end: true). " +
        $"Returns {{total_turns, offset, next_offset, turns}}: total_turns counts every listed turn, offset is the page's position in that list, and next_offset is where the next page starts, null on the last page. Without paging arguments the page is the first {DefaultPageSize} turns. " +
        "Pass last: N for the N most recent turns, or offset and limit to page from the start. " +
        "Each turn carries turn_index, prose (1-3 sentence summary; may be null for trivial/older turns), user_prompt, assistant_text (the assistant's final reply in that turn), plan, tools, files, start_event_number and end_event_number, and token counts. " +
        $"user_prompt, assistant_text and plan are cut at {TextLimit} characters unless full_text is true; get_turn returns one turn in full. " +
        "Below full access user_prompt, assistant_text and plan are blank. Call get_turn(session_id, turn_index) for one turn's full transcript, or get_session_summary for the whole-session narrative.",
        new(
            "object",
            new() {
                ["session_id"] = new("string", "Session ID (from search_sessions or get_session_summary)."),
                ["last"]       = new("integer", "The N most recent turns. Cannot be combined with offset."),
                ["offset"]     = new("integer", "Turns to skip from the start. Default 0."),
                ["limit"]      = new("integer", $"Most turns to return, at least 1. Default {DefaultPageSize} unless last is given."),
                ["full_text"]  = new("boolean", $"Return user_prompt, assistant_text and plan uncut. Default false (cut at {TextLimit} characters).")
            },
            ["session_id"]
        ),
        McpToolAnnotations.Read
    );

    internal static Paging ReadPaging(JsonObject? args) {
        var offset = ReadNonNegative(args, "offset");
        var limit  = ReadNonNegative(args, "limit");

        // A zero-row page would answer next_offset equal to offset, a continuation that never moves.
        if (limit == 0) throw new ArgumentException("limit must be at least 1.");
        var last   = ReadNonNegative(args, "last");

        if (offset is not null && last is not null)
            throw new ArgumentException("last counts from the end, so it cannot be combined with offset.");

        return new(offset, limit ?? (last is null ? DefaultPageSize : null), last);
    }

    internal static string BuildUrl(string baseUrl, JsonObject? args, out Paging paging) {
        var id = args?["session_id"]?.GetValue<string>()
         ?? throw new ArgumentException("Missing required argument: session_id");

        paging = ReadPaging(args);

        var qs = new List<string>();
        if (paging.Offset is { } o) qs.Add($"offset={o}");
        if (paging.Limit is { } l) qs.Add($"limit={l}");
        if (paging.Last is { } n) qs.Add($"last={n}");

        var url = $"{baseUrl}/api/sessions/{Uri.EscapeDataString(id)}/turns";

        return qs.Count == 0 ? url : url + "?" + string.Join("&", qs);
    }

    /// <summary>The outline's length from <see cref="TotalCountHeader"/>, or null from a server that does not page.</summary>
    internal static int? ReadTotal(HttpResponseMessage response) =>
        response.Headers.TryGetValues(TotalCountHeader, out var values)
     && int.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var total)
            ? total
            : null;

    /// <summary>The page as the tool answers it. With <paramref name="total"/> null the body is the whole outline and
    /// is cut here; otherwise the server already cut it.</summary>
    internal static string ProjectPage(string body, int? total, Paging paging, bool fullText) {
        using var doc = JsonDocument.Parse(body);

        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new JsonException("The turns response is not an array.");

        var rows   = doc.RootElement.EnumerateArray().ToList();
        var length = total ?? rows.Count;
        var start  = paging.StartIn(length);

        if (total is null) {
            var count = Math.Min(paging.Limit ?? int.MaxValue, rows.Count - start);
            rows = rows.GetRange(start, count);
        }

        var next = start + rows.Count < length ? start + rows.Count : (int?)null;

        var buffer = new ArrayBufferWriter<byte>();

        using (var w = new Utf8JsonWriter(buffer)) {
            w.WriteStartObject();
            w.WriteNumber("total_turns", length);
            w.WriteNumber("offset", start);
            if (next is { } n) w.WriteNumber("next_offset", n); else w.WriteNull("next_offset");
            w.WriteStartArray("turns");

            foreach (var row in rows) WriteRow(w, row, fullText);

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>The outline's length from its header, or null. An older server sends no header and every turn in the
    /// body, which is left unread: one number is not worth downloading the whole outline on every summary.</summary>
    internal static async Task<int?> FetchTurnCountAsync(HttpClient client, string baseUrl, string sessionId, CancellationToken ct) {
        try {
            using var response = await client.GetAsync(
                $"{baseUrl}/api/sessions/{Uri.EscapeDataString(sessionId)}/turns?last=1", HttpCompletionOption.ResponseHeadersRead, ct);

            return response.IsSuccessStatusCode ? ReadTotal(response) : null;
        } catch (Exception ex) {
            await Console.Error.WriteLineAsync($"kcap mcp sessions: turn count lookup failed ({ex.GetType().Name}: {ex.Message}); returning the summary without it.", CancellationToken.None);

            return null;
        }
    }

    static void WriteRow(Utf8JsonWriter w, JsonElement row, bool fullText) {
        if (fullText || row.ValueKind != JsonValueKind.Object) {
            row.WriteTo(w);

            return;
        }

        w.WriteStartObject();

        foreach (var property in row.EnumerateObject()) {
            if (property.Value.ValueKind == JsonValueKind.String
             && ShortenedFields.Contains(property.Name)
             && property.Value.GetString() is { Length: > TextLimit } text) {
                w.WriteString(property.Name, Shorten(text));
            } else {
                property.WriteTo(w);
            }
        }

        w.WriteEndObject();
    }

    internal static string Shorten(string text) {
        var cut = TextLimit;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;

        return $"{text[..cut]}… [{text.Length - cut} more characters]";
    }

    static int? ReadNonNegative(JsonObject? args, string key) {
        if (!McpToolArguments.TryReadIntLenient(args, key, out var value)) return null;

        return value >= 0 ? value : throw new ArgumentException($"{key} must not be negative.");
    }
}
