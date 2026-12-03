using System.Text;
using System.Text.RegularExpressions;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// Watches a spawned CLI's PTY output for Claude Code's one-time startup dialogs (Bypass-Permissions
/// consent, workspace trust), which a hosted, UNATTENDED launch (a review-flow reviewer) can never
/// dismiss — it would otherwise block forever and die silently at the server's 30s "waiting for
/// session id" timeout.
///
/// Maintains a bounded, ANSI-stripped rolling window so a banner split across PTY reads still
/// matches. A signature trips only when ALL its markers — including the STRUCTURAL numbered
/// menu layout ("1. No, exit" / "2. Yes, I accept"), not just the loose phrases — are present, so
/// prose that merely mentions "bypass permissions mode" (like this file) can't false-trip.
/// Defence-in-depth: the orchestrator also scans only during the pre-session phase, so ordinary
/// session output never reaches the detector. Once tripped it latches.
///
/// Text-only + source-generated regex — no reflection — safe in the NativeAOT daemon.
/// </summary>
internal sealed partial class ConsentDialogDetector {
    /// <summary>A known blocking dialog: it trips when every marker is present in the window.</summary>
    /// <param name="Markers">Ordinal-ignore-case substrings that must ALL be present to trip.</param>
    /// <param name="Message">The actionable, human-readable failure reported to the server.</param>
    /// <param name="Trust">The workspace-trust dialog, which the daemon answers itself for a tree it trusted.</param>
    readonly record struct Signature(string[] Markers, string Message, bool Trust = false);

    static readonly Signature[] Signatures = [
        // Bypass-Permissions consent dialog. Requires the headline PLUS BOTH numbered menu options
        // ("1. No, exit" / "2. Yes, I accept") — the rendered selection layout, which prose/source
        // that merely quotes the phrases does not reproduce. This structural set is what keeps a
        // reviewer reading this file (or any doc that names the feature) from tripping a false wedge.
        new(
            ["bypass permissions mode", "1. no, exit", "2. yes, i accept"],
            "Claude is blocked on the Bypass-Permissions consent dialog and cannot be accepted "
          + "unattended. Accept it once by launching Claude interactively on this host and choosing "
          + "\"Yes, I accept\" (or by setting \"skipDangerousModePermissionPrompt\": true in the Claude "
          + "user settings), then retry the launch."),
        // Workspace-trust dialog. The headline question is already highly specific; pairing it with a
        // numbered menu option keeps it structural (a numbered selection, not loose prose).
        new(
            ["do you trust the files in this", "1. yes, proceed"],
            TrustBlocked, Trust: true),
        // The same dialog from Claude 2.1.309 on: unnumbered options, "No, exit" first.
        new(["quick safety check", "yes, i trust this folder"], TrustBlocked, Trust: true),
    ];

    const string TrustBlocked =
        "Claude is blocked on the workspace-trust dialog and cannot be accepted unattended. Trust "
      + "the folder once by launching Claude interactively in it, then retry the launch.";

    // The banner box is well under this; the whole dialog (headline + wrapped explanation + options)
    // fits, so both markers of a multi-line signature co-exist in the window at once. Cheap in memory.
    const int WindowChars = 16384;

    readonly StringBuilder _window = new();
    readonly bool          _watchesTrust;

    /// <param name="watchesTrust">False where the daemon answers the trust dialog itself.</param>
    public ConsentDialogDetector(bool watchesTrust = true) => _watchesTrust = watchesTrust;
    string?                _tripped;

    /// <summary>True once a blocking dialog has been detected (latched).</summary>
    public bool Tripped => _tripped is not null;

    /// <summary>
    /// Feeds one raw PTY chunk. Returns the actionable failure message once a blocking dialog is
    /// detected (and on every call thereafter — it latches), else <c>null</c>. Never throws:
    /// decoding is lenient and matching is pure string work.
    /// </summary>
    public string? Observe(ReadOnlySpan<byte> chunk) {
        if (_tripped is not null) return _tripped;
        if (chunk.IsEmpty) return null;

        // Markers are ASCII, so a multi-byte char torn at a chunk boundary (box-drawing glyphs) only
        // corrupts non-marker glyphs — never the ASCII markers themselves.
        var text = Encoding.UTF8.GetString(chunk);
        Append(StripAnsi(text));

        var window = _window.ToString();

        foreach (var sig in Signatures) {
            if (!_watchesTrust && sig.Trust) continue;
            var all = true;
            foreach (var marker in sig.Markers) {
                if (!window.Contains(marker, StringComparison.OrdinalIgnoreCase)) { all = false; break; }
            }

            if (all) return _tripped = sig.Message;
        }

        return null;
    }

    void Append(string text) {
        _window.Append(text);

        if (_window.Length > WindowChars) {
            _window.Remove(0, _window.Length - WindowChars);
        }
    }

    static string StripAnsi(string s) => AnsiRegex().Replace(s, "");

    // CSI (colour/cursor/erase), OSC (…BEL), charset-select, and private-mode sequences — the same
    // families AgentOrchestrator strips for its terminal-text extraction.
    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]|\x1B\].*?\x07|\x1B[()][AB012]|\x1B[=>]")]
    private static partial Regex AnsiRegex();
}
