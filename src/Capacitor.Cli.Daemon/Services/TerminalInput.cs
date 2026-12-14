namespace Capacitor.Cli.Daemon.Services;

/// <summary>Tells keystrokes that can put text in a field from ones that only move, select, delete or submit.</summary>
internal static class TerminalInput {
    const byte Esc = 0x1b;

    /// <summary>True when <paramref name="data"/> holds a printable character outside an escape sequence, or a key the
    /// kitty keyboard protocol encodes, which can be one. A byte after a lone ESC is read on its own, so an Alt chord
    /// counts as the character it carries.</summary>
    internal static bool CarriesText(ReadOnlySpan<byte> data) {
        for (var i = 0; i < data.Length;) {
            if (data[i] != Esc) {
                if (data[i] is >= 0x20 and not 0x7f) return true;
                i++;
                continue;
            }

            var rest = data[i..];
            switch (rest.Length > 1 ? rest[1] : Esc) {
                case (byte)'[':
                    var final = 2;
                    while (final < rest.Length && rest[final] is < 0x40 or > 0x7e) final++;
                    if (final < rest.Length && rest[final] == (byte)'u') return true;
                    i += Math.Min(final + 1, rest.Length);
                    break;
                case (byte)'O':
                    i += Math.Min(3, rest.Length);
                    break;
                default:
                    i++;
                    break;
            }
        }

        return false;
    }
}
