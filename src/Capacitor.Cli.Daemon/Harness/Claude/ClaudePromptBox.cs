namespace Capacitor.Cli.Daemon.Harness.Claude;

/// Reads whether Claude Code's prompt box is on the live screen: a full-width rule above and below a
/// row that starts with the prompt mark. A dialog takes its place, and Claude draws it again only once
/// it is ready to take typed input.
internal static class ClaudePromptBox {
    const char Prompt = '❯';

    // The box grows with the text typed into it; past this it is not the box.
    const int MaxRows = 12;

    internal static bool IsShown(string screen) => Find(screen.Split('\n')) is not null;

    /// <summary>The text in the box, its rows joined by newlines, without the prompt mark; null when the
    /// box is not on screen. A suggestion Claude shows in an empty box reads as text too.</summary>
    internal static string? Text(string screen) {
        var lines = screen.Split('\n');
        if (Find(lines) is not { } box) return null;

        var (top, bottom) = box;

        var rows = lines[(top + 1)..bottom].Select(l => l.TrimEnd()).ToArray();
        rows[0] = rows[0][1..].TrimStart(' ', ' ');

        return string.Join('\n', rows);
    }

    /// <summary>The row of the box's upper rule; null when the box is not on screen.</summary>
    internal static int? Top(string[] lines) => Find(lines)?.Top;

    static (int Top, int Bottom)? Find(string[] lines) {
        var bottom = Array.FindLastIndex(lines, IsEdge);
        if (bottom < 1) return null;

        var top = Array.FindLastIndex(lines, bottom - 1, IsEdge);
        if (top < 0 || bottom - top > MaxRows) return null;

        return lines[top + 1].StartsWith(Prompt) ? (top, bottom) : null;
    }

    static bool IsEdge(string line) {
        var trimmed = line.TrimEnd();
        return trimmed.Length >= 8 && trimmed.All(c => c is '─' or '━');
    }
}
