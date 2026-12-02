namespace Capacitor.Models.Transcripts.ContextLog;

/// The text kcap's group chat sends an agent, read back from its session: the marker, a head of instructions ending at
/// a blank line, <c>shared-context</c> blocks and kcap's own read_log lines, then the person's message, which is all the
/// session should show as theirs. A paste block Claude Code records around the whole is seen through.
public static class SharedContextEnvelope {
    /// Opens a message the group sends with no context.
    public const string PlainLine = "[kcap: from the group chat]";

    const string PasteOpen = "<pasted_content id=\"";
    const string Open      = "<shared-context>";
    const string Close     = "</shared-context>";

    /// Where the person's own message sits in <paramref name="text"/>, empty when the envelope carries none; null when the
    /// text is not a whole envelope.
    public static (int Start, int Length)? MessageRange(string text) {
        var (start, end) = PasteBounds(text) ?? (0, text.Length);
        while (start < end && char.IsWhiteSpace(text[start])) start++;

        if (OpensWith(text, start, end, PlainLine) is { } plain) return Trimmed(text, plain, end);
        if (OpensWith(text, start, end, ContextEnvelopeMarker.Line) is not { } at) return null;

        // The head runs to the first blank line.
        while (at < end && LineAt(text, at, end) is var (line, next) && line.Length > 0) at = next;

        while (at < end) {
            var (line, next) = LineAt(text, at, end);
            if (line.Length == 0 || IsKcapLine(line)) {
                at = next;
                continue;
            }
            if (line.SequenceEqual(Open)) {
                var closed = false;
                for (at = next; at < end;) {
                    (line, next) = LineAt(text, at, end);
                    at = next;
                    if (line.SequenceEqual(Close)) {
                        closed = true;
                        break;
                    }
                }
                if (!closed) return null;
                continue;
            }

            return Trimmed(text, at, end);
        }

        return (end, 0);
    }

    static bool IsKcapLine(ReadOnlySpan<char> line) =>
        line.StartsWith("earlier_items_omitted: ") || line.StartsWith("You missed ") && line.Contains("read_log", StringComparison.Ordinal)
     || line.StartsWith("[kcap: ");

    static (int Start, int Length) Trimmed(string text, int start, int end) {
        while (start < end && char.IsWhiteSpace(text[start])) start++;
        while (end > start && char.IsWhiteSpace(text[end - 1])) end--;

        return (start, end - start);
    }

    static int? OpensWith(string text, int at, int end, string line) {
        if (end - at < line.Length || string.CompareOrdinal(text, at, line, 0, line.Length) != 0) return null;
        var after = at + line.Length;
        if (after == end) return after;
        if (text[after] == '\r' && after + 1 < end && text[after + 1] == '\n') return after + 2;

        return text[after] == '\n' ? after + 1 : null;
    }

    static (string Line, int Next) LineAt(string text, int at, int end) {
        var newline = text.IndexOf('\n', at, end - at);
        var stop    = newline < 0 ? end : newline;
        var line    = text[at..stop].TrimEnd('\r');

        return (line, newline < 0 ? end : newline + 1);
    }

    /// The inside of a single paste block that is the whole text, as Claude Code records a pasted prompt.
    static (int Start, int End)? PasteBounds(string text) {
        var open = 0;
        while (open < text.Length && char.IsWhiteSpace(text[open])) open++;
        if (string.CompareOrdinal(text, open, PasteOpen, 0, PasteOpen.Length) != 0) return null;

        var idEnd = text.IndexOf("\">", open + PasteOpen.Length, StringComparison.Ordinal);
        if (idEnd < 0) return null;
        var id    = text[(open + PasteOpen.Length)..idEnd];
        var start = idEnd + 2;
        if (start < text.Length && text[start] == '\r') start++;
        if (start >= text.Length || text[start] != '\n') return null;
        start++;

        var close = text.LastIndexOf("</pasted_content id=\"" + id + "\">", StringComparison.Ordinal);
        if (close < start || !string.IsNullOrWhiteSpace(text[(close + PasteOpen.Length + id.Length + 3)..])) return null;

        return (start, close);
    }
}
