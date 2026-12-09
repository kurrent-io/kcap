using System.Globalization;
using System.Text;

namespace Capacitor.App.ViewModels;

/// A prompt's <paramref name="Number"/> counts from the first prompt loaded, so it names the turn only once
/// the session's start is loaded (<paramref name="Numbered"/>); until then each older page would renumber it.
internal sealed record ChatTurnDestination(ChatItemViewModel Row, int ProjectedIndex, int Number, bool Folded, bool Partial, bool Numbered = true) {
    public string Title => Row switch {
        UserTurnItem { IsUndelivered: true } => "Undelivered prompt",
        UserTurnItem when Numbered => string.Create(CultureInfo.CurrentCulture, $"Turn {Number}"),
        UserTurnItem => "Prompt",
        ShellCommandItem { HasCommand: true } => "Shell command",
        SystemNoteItem note => note.Label,
        _ when Partial => "Continued turn",
        _ => "Agent output",
    };

    public string Detail {
        get {
            var text = Row switch {
                UserTurnItem user => Snippet(user.Text, user.HasAttachments ? "Attachments only" : "Empty prompt"),
                ShellCommandItem shell => Snippet(shell.Command, ""),
                SystemNoteItem note => Snippet(note.Text, ""),
                AssistantTextItem reply => Snippet(reply.Text, "Agent reply"),
                _ when Partial => "Prompt is in earlier history",
                _ => "",
            };
            return Folded ? (text.Length == 0 ? "Folded topic" : $"Folded topic · {text}") : text;
        }
    }

    public string? Time => Timestamp?.Label;

    public ChatTimestamp? Timestamp => Row switch {
        UserTurnItem user => user.Time,
        AssistantTextItem reply => reply.Time,
        _ => null,
    };

    static string Snippet(string text, string fallback) {
        const int limit = 100;
        var result = new StringBuilder(limit);
        var space = false;
        Span<char> chars = stackalloc char[2];
        // Bound work even for a large paste with no visible characters near its start.
        foreach (var rune in text.AsSpan(0, Math.Min(text.Length, limit * 4)).EnumerateRunes()) {
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune)) {
                space = result.Length > 0;
                continue;
            }
            if (result.Length + (space ? 1 : 0) + rune.Utf16SequenceLength > limit) {
                result.Append('…');
                break;
            }
            if (space) result.Append(' ');
            space = false;
            result.Append(chars[..rune.EncodeToUtf16(chars)]);
        }
        // A scan that stopped before any visible text proves nothing about the rest, so it is not called empty.
        if (result.Length == 0 && text.Length > limit * 4) return "…";
        return result.Length > 0 ? result.ToString() : fallback;
    }
}
