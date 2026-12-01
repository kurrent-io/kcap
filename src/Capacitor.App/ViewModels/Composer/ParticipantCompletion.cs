using System.Text.RegularExpressions;

namespace Capacitor.App.ViewModels.Composer;

/// The participants an "@query" can ask, ranked by whether their name starts with or contains the query, then the
/// harnesses it could invite and ask.
/// <param name="invitePicked">Told an <see cref="InviteMention"/> was picked.</param>
public sealed partial class ParticipantCompletion(Func<IReadOnlyList<ParticipantMention>> guests,
        Func<IReadOnlyList<InviteMention>>? invitable = null, Action<InviteMention>? invitePicked = null) {
    [GeneratedRegex("""(?:^|\s)(@(?<q>[^\s"]*))$""")]
    private static partial Regex Query();

    /// Null when no "@query" ends at the caret.
    public IReadOnlyList<object>? Rows(string text, int caret) {
        if (Query().Match(text[..Math.Clamp(caret, 0, text.Length)]) is not { Success: true } match) return null;
        var query = match.Groups["q"].Value;

        return [.. Matching(guests(), g => g.Display, query), .. Matching(invitable?.Invoke() ?? [], i => i.Display, query)];
    }

    static IEnumerable<object> Matching<T>(IEnumerable<T> rows, Func<T, string> display, string query) where T : notnull => rows
        .Where(r => display(r).Contains(query, StringComparison.OrdinalIgnoreCase))
        .OrderBy(r => !display(r).StartsWith(query, StringComparison.OrdinalIgnoreCase))
        .Cast<object>();

    public static (string Text, int Caret) Insert(ParticipantMention row, string text, int caret) => Insert(row.Display, text, caret);

    public static (string Text, int Caret) Insert(InviteMention row, string text, int caret) => Insert(row.Display, text, caret);

    public void PickInvite(InviteMention row) => invitePicked?.Invoke(row);

    static (string Text, int Caret) Insert(string display, string text, int caret) {
        var start = Query().Match(text[..caret]).Groups[1].Index;
        var inserted = $"@{display} ";

        return (text[..start] + inserted + text[caret..], start + inserted.Length);
    }

    /// The span of the "@{Display}" token <see cref="Insert(ParticipantMention, string, int)"/> put just before <paramref name="caret"/>.
    public static (int Start, int Length) TokenBefore(ParticipantMention row, int caret) =>
        (caret - row.Display.Length - 2, row.Display.Length + 1);
}
