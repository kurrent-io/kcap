using System.Collections.Frozen;
using System.Text;
using Capacitor.Cli.Commands;

namespace Capacitor.Cli;

/// <summary>Writes through to <paramref name="inner"/> with the characters kcap decorates with (the status marks and
/// punctuation, bullets and box drawing) as ASCII, and every other character as it is. It sees characters, not who
/// wrote them, so the same character in a transcript, a session title or a JSON body is rewritten too. Only
/// characters in the Basic Multilingual Plane are mapped, so a surrogate pair split across two writes reaches the
/// encoder intact.</summary>
sealed class DecorationAsciiWriter(TextWriter inner) : TextWriter {
    static readonly FrozenDictionary<char, string> Substitutes = StatusGlyphs.Substitutes
        .Select(s => (Glyph: s.Glyph.Single(), s.Plain))
        .Concat(new (char Glyph, string Plain)[] { ('•', "*"), ('↳', ">") })
        .ToFrozenDictionary(s => s.Glyph, s => s.Plain);

    public override Encoding Encoding => inner.Encoding;

    public override void Write(char value) {
        if (Map(value) is { } plain) inner.Write(plain);
        else inner.Write(value);
    }

    public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));

    public override void Write(string? value) => Write(value.AsSpan());

    public override void Write(ReadOnlySpan<char> buffer) {
        var start = 0;

        for (var i = 0; i < buffer.Length; i++) {
            if (Map(buffer[i]) is not { } plain) continue;

            inner.Write(buffer[start..i]);
            inner.Write(plain);
            start = i + 1;
        }

        inner.Write(buffer[start..]);
    }

    public override void Flush() => inner.Flush();

    protected override void Dispose(bool disposing) {
        if (disposing) inner.Dispose();

        base.Dispose(disposing);
    }

    static string? Map(char c) =>
        c is >= '\u2500' and <= '\u257F' ? Box(c) : Substitutes.GetValueOrDefault(c);

    /// <summary>A box-drawing character as the ASCII line it stands for: a horizontal one as "-", a vertical one as
    /// "|", a diagonal as itself, and a corner, tee or cross as "+".</summary>
    static string Box(char c) => c switch {
        '─' or '━' or '┄' or '┅' or '┈' or '┉' or '╌' or '╍' or '═'
            or '╴' or '╶' or '╸' or '╺' or '╼' or '╾' => "-",
        '│' or '┃' or '┆' or '┇' or '┊' or '┋' or '╎' or '╏' or '║'
            or '╵' or '╷' or '╹' or '╻' or '╽' or '╿' => "|",
        '╱' => "/",
        '╲' => "\\",
        '╳' => "x",
        _   => "+"
    };
}
