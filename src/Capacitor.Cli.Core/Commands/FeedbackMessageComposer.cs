namespace Capacitor.Cli.Core.Commands;

/// <summary>The one wire message a desktop report sends: the reporter's text and a trailer naming
/// the client. The server trims and caps the whole message, so the cap is checked on the composed
/// value, never on the reporter's text alone.</summary>
public static class FeedbackMessageComposer {
    public const int MaxLength = 8000;

    public static string Compose(string userText, string trailer) => $"{userText.Trim()}\n\n{trailer}";

    /// A starting text for the report form, ending in the empty line the reporter writes under. The
    /// text is cut from its tail, so a header at its head survives, and what remains still fits with
    /// the trailer.
    public static string Prefill(string text, string trailer) {
        var room = MaxLength - Compose("", trailer).Length;
        var fitted = text.Trim();
        if (fitted.Length > room) {
            var keep = Math.Max(0, room - 1);
            if (keep > 0 && char.IsHighSurrogate(fitted[keep - 1])) keep--;
            fitted = fitted[..keep] + "…";
        }
        return fitted + "\n\n";
    }

    public static int Remaining(string userText, string trailer) => MaxLength - Compose(userText, trailer).Length;
}
