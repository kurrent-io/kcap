using System.Text;
using System.Text.RegularExpressions;

namespace Capacitor.App.Services;

/// What the emulator sends that a remote PTY must not get. Its answers to the program's own queries (cursor position,
/// device attributes, focus, OSC colours) arrive there as keystrokes and can pick a prompt's default. A pointer moving
/// with no button held, which any-motion tracking reports, is input nobody typed, sent once per cell crossed. Both come
/// glued to real input, so they are stripped rather than matched. The web viewer strips the same set.
public static partial class TerminalReportFilter {
    // A hover's button code is motion (32) plus no button (3) plus any of Shift 4, Alt 8, Ctrl 16; urxvt and the legacy
    // encodings add 32. A held button leaves 0-2 in the low bits, so clicks, drags and the wheel never match.
    [GeneratedRegex(
        @"\x1b\[[?>]?[0-9;]*[Rcn]|\x1b\[[IO]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)"
        + @"|\x1b\[<(?:35|39|43|47|51|55|59|63);[0-9]+;[0-9]+M"
        + @"|\x1b\[(?:67|71|75|79|83|87|91|95);[0-9]+;[0-9]+M"
        + @"|\x1b\[M[CGKOSW\[_](?:[\x20-\x7f]|[\xc2-\xdf][\x80-\xbf]){2}")]
    private static partial Regex Reports();

    public static byte[] Strip(byte[] input) {
        if (Array.IndexOf(input, (byte)0x1b) < 0) return input;
        // Latin-1 maps each byte to one char and back, so UTF-8 sequences outside the matches survive intact.
        return Encoding.Latin1.GetBytes(Reports().Replace(Encoding.Latin1.GetString(input), ""));
    }
}
