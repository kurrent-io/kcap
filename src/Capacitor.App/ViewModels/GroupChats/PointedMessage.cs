namespace Capacitor.App.ViewModels.GroupChats;

/// The group message an ask is about. Excerpt is its first line, at most 80 characters.
public sealed record PointedMessage(Guid MessageId, string AuthorDisplay, string Excerpt) {
    public const int ExcerptLength = 80;

    public static string ExcerptOf(string text) {
        var line = text.AsSpan().TrimStart();
        if (line.IndexOfAny('\r', '\n') is >= 0 and var end) line = line[..end];
        line = line.TrimEnd();

        return line.Length <= ExcerptLength ? line.ToString() : line[..ExcerptLength].ToString();
    }
}
