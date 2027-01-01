using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Pty;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.Claude;

/// Keeps one emulated copy of a Claude agent's screen and reads the menus it shows off it. Every
/// reader shares the screen, so a chunk is emulated once however many menus are looked for.
internal sealed class ClaudeScreenWatcher {
    readonly AnsiScreen _screen;
    TerminalDialogDto? _dialog;

    public ClaudeScreenWatcher(int cols = PtyDefaults.Cols, int rows = PtyDefaults.Rows) {
        if (!AnsiScreen.Fits(cols, rows)) (cols, rows) = (PtyDefaults.Cols, PtyDefaults.Rows);
        _screen = new AnsiScreen(cols, rows);
    }

    /// The copy must stay the PTY's size: Claude's redraws move the cursor relative to the width it
    /// drew for, and that width decides where a label wrapped. A size that cannot be allocated is
    /// ignored, so the read loop that owns this screen keeps running.
    public void Resize(int cols, int rows) {
        if (AnsiScreen.Fits(cols, rows)) _screen.Resize(cols, rows);
    }

    public ClaudeSignInWatch SignIn { get; } = new();

    /// <summary>What the screen shows after <paramref name="chunk"/>. <c>Composer</c> is the prompt box's text, null
    /// when the box is not on screen. <c>SignInKeys</c> are the keys the sign-in watch answers with, to be written to
    /// the PTY; null when there are none.</summary>
    public (UsageLimitNoticeDto? UsageLimit, TerminalDialogDto? Dialog, string? Composer, bool SignedOut, byte[]? SignInKeys) Observe(ReadOnlySpan<byte> chunk) {
        _screen.Write(chunk);
        var text = _screen.Text();
        var read = ClaudeTerminalDialogDetector.Read(text, _screen.Cols);
        var composer = ClaudePromptBox.Text(text);
        // A blank snapshot is what an erase leaves between two draws, so it is read as mid-redraw too.
        var signInKeys = SignIn.Observe(text, midRedraw: read.IncompleteRedraw || string.IsNullOrWhiteSpace(text), atPrompt: composer is not null);
        var dialog = read.Dialog;
        // A chunk can end with the cursor on its new row and still on the old one, so the choices
        // already read stay until the heading changes. A finished menu with no choices, such as a
        // checkbox list, is a different dialog and must not inherit them.
        if (read.IncompleteRedraw && dialog is not null
            && _dialog is { Options.Count: > 0 } && _dialog.Heading == dialog.Heading)
            dialog = _dialog;
        else if (read.IncompleteRedraw && dialog is null)
            dialog = _dialog;
        _dialog = dialog;
        return (ClaudeUsageLimitDetector.Parse(text), dialog, composer, SignIn.SignedOut, signInKeys);
    }
}
