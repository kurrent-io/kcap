using System.Text.RegularExpressions;

namespace Capacitor.App.ViewModels.Composer;

/// The participants an "@query" can ask, ranked by whether their name starts with or contains the query.
public sealed partial class ParticipantCompletion(Func<IReadOnlyList<ParticipantMention>> guests) {
    [GeneratedRegex("""(?:^|\s)(@(?<q>[^\s"]*))$""")]
    private static partial Regex Query();

    /// Null when no "@query" ends at the caret.
    public IReadOnlyList<object>? Rows(string text, int caret) {
        if (Query().Match(text[..Math.Clamp(caret, 0, text.Length)]) is not { Success: true } match) return null;
        var query = match.Groups["q"].Value;

        return [.. guests()
            .Where(g => g.Display.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(g => !g.Display.StartsWith(query, StringComparison.OrdinalIgnoreCase))];
    }

    public static (string Text, int Caret) Insert(ParticipantMention row, string text, int caret) {
        var start = Query().Match(text[..caret]).Groups[1].Index;
        var inserted = $"@{row.Display} ";

        return (text[..start] + inserted + text[caret..], start + inserted.Length);
    }

    /// The span of the "@{Display}" token <see cref="Insert"/> put just before <paramref name="caret"/>.
    public static (int Start, int Length) TokenBefore(ParticipantMention row, int caret) =>
        (caret - row.Display.Length - 2, row.Display.Length + 1);
}
