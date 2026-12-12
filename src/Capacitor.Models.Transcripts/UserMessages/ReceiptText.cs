using System.Globalization;
using System.Text;
using Capacitor.Models.Transcripts.Harness.Claude;

namespace Capacitor.Models.Transcripts.UserMessages;

/// <summary>
/// The form a sent message and the row recording it are compared in. A TUI rewrites what it records: Claude Code wraps
/// a long paste in a block, folds CRLF to LF, expands tabs to spaces, drops format characters such as zero-width spaces,
/// and trims the prompt. Both sides fold the same way, so only those differences are forgiven: every other character,
/// line breaks included, must still agree. The server compares a dispatch with its receipt in the same form.
/// </summary>
public static class ReceiptText {
    public static string Of(string text) => Normalize(ClaudePastedContent.Unwrap(text));

    public static string Normalize(string text) {
        var folded = DropUnstorable(text);
        var built  = new StringBuilder(folded.Length);
        var space  = false;

        for (var i = 0; i < folded.Length; i++) {
            var c = folded[i];

            if (c == '\r') {
                if (i + 1 < folded.Length && folded[i + 1] == '\n') continue;

                c = '\n';
            }

            if (c is ' ' or '\t') {
                space = true;

                continue;
            }

            if (char.IsHighSurrogate(c) && i + 1 < folded.Length && char.IsLowSurrogate(folded[i + 1])) {
                var rune = new Rune(c, folded[i + 1]);
                i++;

                if (IsInvisible(rune)) continue;

                AppendSpace(built, ref space);
                built.Append(rune);

                continue;
            }

            if (IsInvisible(new Rune(char.IsSurrogate(c) ? '\uFFFD' : c))) continue;

            if (c == '\n') {
                space = false;
                built.Append('\n');

                continue;
            }

            AppendSpace(built, ref space);
            built.Append(c);
        }

        return built.ToString().Trim();
    }

    // A run of blanks counts as one, so a tab and the spaces it was expanded to agree; at the end of a line it counts
    // as none.
    static void AppendSpace(StringBuilder built, ref bool space) {
        if (space && built.Length > 0) built.Append(' ');

        space = false;
    }

    // Private-use glyphs, variation selectors, NBSP and compatibility forms survive a paste, so they stay significant.
    static bool IsInvisible(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.OtherNotAssigned;

    // NUL and lone surrogates, which Postgres can't store, so the server's copy of a row never carries them.
    static string DropUnstorable(string text) {
        if (!HasUnstorable(text)) return text;

        var built = new StringBuilder(text.Length);

        for (var i = 0; i < text.Length; i++) {
            var c = text[i];
            if (c == '\0') continue;

            if (char.IsHighSurrogate(c)) {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) {
                    built.Append(c).Append(text[i + 1]);
                    i++;
                }
            } else if (!char.IsLowSurrogate(c)) {
                built.Append(c);
            }
        }

        return built.ToString();
    }

    static bool HasUnstorable(string text) {
        foreach (var c in text)
            if (c == '\0' || char.IsSurrogate(c)) return true;

        return false;
    }
}
