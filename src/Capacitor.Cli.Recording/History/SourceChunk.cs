using System.Security.Cryptography;
using Capacitor.Cli.Core.History;

namespace Capacitor.Cli.Recording.History;

/// <summary>A run of whole lines read past a cursor, with what it takes to say where reading stopped after any of them.
/// Blank lines are counted and left out.</summary>
/// <param name="Head">The file's first bytes as verified or read, at most <see cref="SourceReader.FingerprintLength"/>.</param>
/// <param name="Before">The verified bytes just before <paramref name="Start"/>, as many.</param>
/// <param name="Bytes">What was read from <paramref name="Start"/> on, through the last of the lines.</param>
/// <param name="NextLine">The first line after the chunk.</param>
/// <param name="Unterminated">The chunk's last line had no newline yet.</param>
/// <param name="More">The file holds whole lines past the chunk.</param>
/// <param name="Partial">The file ends in a line still being written, which the chunk leaves out.</param>
sealed record SourceChunk(
        SourceCursor From, IReadOnlyList<SourceLine> Lines, byte[] Head, byte[] Before, long Start, ReadOnlyMemory<byte> Bytes, int NextLine,
        bool Unterminated, bool More, bool Partial) {
    public static SourceChunk Nothing(SourceCursor from, bool partial = false) =>
        new(from, [], [], [], from.Offset, ReadOnlyMemory<byte>.Empty, from.NextLine, false, More: false, partial);

    public bool IsEmpty => NextLine == From.NextLine;

    /// <summary>Where the source continues once the first <paramref name="count"/> of <see cref="Lines"/> are recorded,
    /// with the blank lines after them when that is all of them.</summary>
    public SourceCursor After(int count) {
        if (IsEmpty) return From;

        var (line, offset) = count < Lines.Count ? (Lines[count].Number, Lines[count].Start) : (NextLine, Start + Bytes.Length);
        if (line == From.NextLine) return From;

        var read = Bytes.Span[..(int)(offset - Start)];
        var head = Head.Length < SourceReader.FingerprintLength ? Joined(Head, read[..Math.Min(read.Length, SourceReader.FingerprintLength - Head.Length)]) : Head;
        var tail = read.Length >= SourceReader.FingerprintLength
            ? read[^SourceReader.FingerprintLength..]
            : Joined(Before.AsSpan(Math.Max(0, Before.Length + read.Length - SourceReader.FingerprintLength)), read);

        return new(line, offset, head.Length, Hash(head), tail.Length, Hash(tail), count >= Lines.Count && Unterminated);
    }

    public static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    static byte[] Joined(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second) => [.. first, .. second];
}
