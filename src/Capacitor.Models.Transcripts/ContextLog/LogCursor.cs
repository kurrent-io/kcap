using System.Globalization;

namespace Capacitor.Models.Transcripts.ContextLog;

/// A log position as an agent sees it: a decimal string, because a JS-based harness loses precision above 2^53.
public static class LogCursor {
    public static string Format(ulong position) => position.ToString(CultureInfo.InvariantCulture);

    /// False on null, blank, a sign, a non-digit or overflow.
    public static bool TryParse(string? text, out ulong position) =>
        ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out position);
}
