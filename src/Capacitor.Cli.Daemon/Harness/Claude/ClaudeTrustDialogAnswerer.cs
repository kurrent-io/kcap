namespace Capacitor.Cli.Daemon.Harness.Claude;

/// <summary>
/// Answers Claude's workspace-trust dialog with "Yes", read off the screen: the arrow that moves the cursor to it, then
/// Enter, once. Claude 2.1.309 lists "No, exit" first and focused, unnumbered; older builds number "1. Yes, proceed"
/// first. Only a screen headed by the trust question counts, so no other dialog is ever answered.
/// </summary>
internal sealed class ClaudeTrustDialogAnswerer {
    static readonly string[] Headlines = ["Quick safety check: Is this a project you created or one you trust?", "Do you trust the files in this folder?"];
    static readonly string[] YesLabels = ["Yes, I trust this folder", "Yes, proceed"];
    const char Cursor = '❯';

    bool _confirmed;
    int  _movedFrom = -1;

    /// <summary>The special key to send for <paramref name="screen"/>, or null.</summary>
    public string? Next(string screen) {
        if (_confirmed) return null;

        var lines = screen.Split('\n');
        var headline = Array.FindIndex(lines, l => Headlines.Any(h => l.Contains(h, StringComparison.Ordinal)));
        if (headline < 0) return null;

        var yes    = Array.FindIndex(lines, headline + 1, l => IsOption(l) && YesLabels.Any(y => Label(l).Equals(y, StringComparison.Ordinal)));
        var cursor = Array.FindIndex(lines, headline + 1, l => l.TrimStart().StartsWith(Cursor));
        if (yes < 0 || cursor < 0) return null;

        if (cursor == yes) {
            _confirmed = true;
            return "Enter";
        }

        // One arrow per cursor position: the next redraw shows whether it moved.
        if (cursor == _movedFrom) return null;
        _movedFrom = cursor;
        return yes > cursor ? "ArrowDown" : "ArrowUp";
    }

    static bool IsOption(string line) => line.Length > 0 && char.IsWhiteSpace(line[0]) || line.TrimStart().StartsWith(Cursor);

    /// <summary>An option row's text without its cursor or number.</summary>
    static string Label(string line) {
        var text = line.Trim().TrimStart(Cursor).Trim();
        var dot  = text.IndexOf(". ", StringComparison.Ordinal);
        return dot > 0 && text[..dot].All(char.IsAsciiDigit) ? text[(dot + 2)..] : text;
    }
}
