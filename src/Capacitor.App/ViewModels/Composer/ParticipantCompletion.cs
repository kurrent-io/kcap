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

        return [.. Matching(guests(), g => g.Handle, query), .. Matching(invitable?.Invoke() ?? [], i => MentionHandles.Of(i.Display), query)];
    }

    static IEnumerable<object> Matching<T>(IEnumerable<T> rows, Func<T, string> handle, string query) where T : notnull => rows
        .Where(r => handle(r).Contains(query, StringComparison.OrdinalIgnoreCase))
        .OrderBy(r => !handle(r).StartsWith(query, StringComparison.OrdinalIgnoreCase))
        .Cast<object>();

    public static (string Text, int Caret) Insert(ParticipantMention row, string text, int caret) => Insert(row.Handle, text, caret);

    public static (string Text, int Caret) Insert(InviteMention row, string text, int caret) => Insert(MentionHandles.Of(row.Display), text, caret);

    public void PickInvite(InviteMention row) => invitePicked?.Invoke(row);

    /// Replaces the whole token the caret is in, the part after the caret included.
    static (string Text, int Caret) Insert(string handle, string text, int caret) {
        var start = Query().Match(text[..caret]).Groups[1].Index;
        var end   = caret;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        var rest = text[end..];
        var token = $"@{handle}";

        return rest.Length > 0 && char.IsWhiteSpace(rest[0])
            ? (text[..start] + token + rest, start + token.Length + 1)
            : (text[..start] + token + " " + rest, start + token.Length + 1);
    }

    /// The span of the "@{Handle}" token <see cref="Insert(ParticipantMention, string, int)"/> put just before <paramref name="caret"/>.
    public static (int Start, int Length) TokenBefore(ParticipantMention row, int caret) =>
        (caret - row.Handle.Length - 2, row.Handle.Length + 1);
}
