using System.Text;

namespace Capacitor.Models.Transcripts.Harness.Claude;

/// <summary>
/// The block Claude Code records a long or multi-line paste in: an open tag with an id, a newline, the pasted text, a
/// newline and a close repeating that id. Either boundary may be a CRLF.
/// </summary>
public static class ClaudePastedContent {
    const string Open = "<pasted_content id=\"";

    /// <summary>
    /// The text with every paste block replaced by what was pasted, blocks inside a block included, so a message that
    /// holds a block reads the same once Claude wraps it in another. A one-line pair, mismatched ids or a missing close
    /// is prose quoting the syntax and stays as typed. Text with no block comes back as the same instance.
    /// </summary>
    public static string Unwrap(string text) {
        // A pass that finds a block drops its tags, so the text shrinks with each one until none is left.
        for (var unwrapped = UnwrapOnce(text); !ReferenceEquals(unwrapped, text); unwrapped = UnwrapOnce(text)) text = unwrapped;

        return text;
    }

    static string UnwrapOnce(string text) {
        var            cursor = 0;
        var            scan   = 0;
        StringBuilder? built  = null;

        while (scan < text.Length) {
            var open = text.IndexOf(Open, scan, StringComparison.Ordinal);
            if (open < 0) break;

            var idStart = open + Open.Length;
            var idEnd   = text.IndexOf('"', idStart);

            if (idEnd < 0 || idEnd + 1 >= text.Length || text[idEnd + 1] != '>') {
                scan = idStart;
                continue;
            }

            var afterOpen = idEnd + 2;
            var newline   = NewlineAt(text, afterOpen);

            if (newline == 0) {
                scan = afterOpen;
                continue;
            }

            var contentStart = afterOpen + newline;
            var close        = string.Concat("\n</pasted_content id=\"", text.AsSpan(idStart, idEnd - idStart), "\">");
            var closeAt      = text.IndexOf(close, contentStart, StringComparison.Ordinal);

            if (closeAt < 0) {
                scan = afterOpen;
                continue;
            }

            // The newline before the close may be a CRLF; its CR belongs to the block, not the paste.
            var contentEnd = closeAt > contentStart && text[closeAt - 1] == '\r' ? closeAt - 1 : closeAt;

            built ??= new StringBuilder(text.Length);
            built.Append(text, cursor, open - cursor);
            built.Append(text, contentStart, contentEnd - contentStart);
            cursor = closeAt + close.Length;
            scan   = cursor;
        }

        if (built is null) return text;

        built.Append(text, cursor, text.Length - cursor);

        return built.ToString();
    }

    static int NewlineAt(string text, int at) =>
        at < text.Length && text[at] == '\n'                               ? 1
      : at + 1 < text.Length && text[at] == '\r' && text[at + 1] == '\n' ? 2
      : 0;
}
