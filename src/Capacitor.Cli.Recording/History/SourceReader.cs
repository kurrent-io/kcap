using System.Text;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.History;

namespace Capacitor.Cli.Recording.History;

/// <summary>Reads an append-only transcript from a byte offset, after checking that the bytes before it are still the ones
/// that were read. Each read is bounded, so a resume reads the two fingerprints and what is new, however long the file
/// is. Line numbers are those a <see cref="StreamReader"/> over the whole file would give, which ids are derived
/// from.</summary>
/// <param name="open">Replaces how the file is opened, for a test that counts what is read.</param>
sealed class SourceReader(Func<string, FileStream>? open = null) {
    /// <summary>How much of the file's start, and of what comes just before the cursor, is checked at each read.</summary>
    public const int FingerprintLength = 4096;

    static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>What one read takes at most; a longer line is taken whole.</summary>
    public int MaxBytes { get; init; } = 1024 * 1024;

    public int MaxLines { get; init; } = 1000;

    /// <param name="final">Nothing more is coming, so a last line that is a whole record is taken without its newline.</param>
    /// <exception cref="HistoryException">The file cannot be read, or is not the one the cursor is in.</exception>
    public async Task<SourceChunk> ReadAsync(string path, SourceCursor cursor, bool final, CancellationToken ct) {
        try {
            await using var file = open?.Invoke(path)
                ?? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0, FileOptions.Asynchronous);

            return await ReadAsync(file, cursor, final, ct).ConfigureAwait(false);
        } catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) {
            // Its agent has yet to write one that nothing was read from.
            return cursor.Offset == 0 ? SourceChunk.Nothing(cursor) : throw Changed("it is gone", e);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            throw new HistoryException(HistoryBlockReason.SourceUnreadable, $"The transcript cannot be read: {e.Message}", e);
        }
    }

    async Task<SourceChunk> ReadAsync(FileStream file, SourceCursor cursor, bool final, CancellationToken ct) {
        var length = file.Length;
        if (length < cursor.Offset) throw Changed("it is shorter than what was recorded");

        var head   = await VerifiedAsync(file, 0, cursor.HeadLength, cursor.HeadHash, ct).ConfigureAwait(false);
        var before = await VerifiedAsync(file, cursor.Offset - cursor.TailLength, cursor.TailLength, cursor.TailHash, ct).ConfigureAwait(false);

        if (length == cursor.Offset) return SourceChunk.Nothing(cursor);

        var (bytes, end) = await WholeLinesAsync(file, cursor.Offset, length, ct).ConfigureAwait(false);
        if (cursor.Offset == 0) RefuseOtherEncodings(bytes);

        // Without a newline the buffer is all there is.
        if (end == 0 && !final) return SourceChunk.Nothing(cursor, partial: bytes.Length > 0);

        var lines  = new List<SourceLine>();
        var number = cursor.NextLine;
        var at     = 0;

        if (cursor.Unterminated) {
            at = TerminatorAt(bytes, 0);
            if (at == 0) throw Changed("its last recorded line has grown");
        } else if (cursor.Offset == 0 && bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble)) {
            at = Encoding.UTF8.Preamble.Length;
        }

        while (at < end && lines.Count < MaxLines) {
            var content = bytes.AsSpan(at, end - at).IndexOfAny((byte)'\r', (byte)'\n');
            Add(content);
            at += content + TerminatorAt(bytes, at + content);
        }

        var unterminated = false;

        if (final && at == end && end < bytes.Length && cursor.Offset + bytes.Length == length) {
            // A chunk's end can only be a whole line or the end of the file.
            var last = Utf8.GetString(bytes.AsSpan(at));

            if (last.AsSpan().IndexOfAny('\r', '\n') < 0 && JsonRecord.IsComplete(last)) {
                Add(bytes.Length - at);
                at           = bytes.Length;
                unterminated = true;
            }
        }

        var next = cursor.Offset + at;

        return number == cursor.NextLine
            ? SourceChunk.Nothing(cursor, partial: next < length)
            : new(cursor, lines, head, before, cursor.Offset, bytes.AsMemory(0, at), number, unterminated, More: at < end || cursor.Offset + bytes.Length < length, Partial: end < bytes.Length && !unterminated);

        void Add(int size) {
            var text = Utf8.GetString(bytes.AsSpan(at, size));
            if (!string.IsNullOrWhiteSpace(text)) lines.Add(new(number, cursor.Offset + at, text));
            number++;
        }
    }

    /// <summary>Reads on until there is a newline, and returns where the last one ends.</summary>
    async Task<(byte[] Bytes, int End)> WholeLinesAsync(FileStream file, long offset, long length, CancellationToken ct) {
        for (long size = MaxBytes;; size *= 4) {
            var bytes = await ReadAsync(file, offset, (int)Math.Min(Math.Min(size, length - offset), Array.MaxLength), ct).ConfigureAwait(false);
            var end   = bytes.AsSpan().LastIndexOf((byte)'\n') + 1;

            if (end > 0 || offset + bytes.Length >= length || bytes.Length == Array.MaxLength) return (bytes, end);
        }
    }

    static int TerminatorAt(byte[] bytes, int at) => bytes.AsSpan(at) switch {
        [(byte)'\r', (byte)'\n', ..]      => 2,
        [(byte)'\r' or (byte)'\n', ..]    => 1,
        _                                 => 0,
    };

    static async Task<byte[]> VerifiedAsync(FileStream file, long offset, int length, string? hash, CancellationToken ct) {
        if (hash is null) return [];

        var bytes = await ReadAsync(file, offset, length, ct).ConfigureAwait(false);

        return SourceChunk.Hash(bytes) == hash ? bytes : throw Changed("what was recorded from it is no longer there");
    }

    static async Task<byte[]> ReadAsync(FileStream file, long offset, int length, CancellationToken ct) {
        var bytes = new byte[length];
        file.Position = offset;
        var read = await file.ReadAtLeastAsync(bytes, length, throwOnEndOfStream: false, ct).ConfigureAwait(false);

        // Cut short, the file shrank while it was read.
        return read == length ? bytes : throw Changed("it is shorter than what was recorded");
    }

    static void RefuseOtherEncodings(byte[] bytes) {
        if (bytes is [0xFE, 0xFF, ..] or [0xFF, 0xFE, ..] or [0, ..])
            throw new HistoryException(HistoryBlockReason.SourceUnreadable, "The transcript is not UTF-8");
    }

    static HistoryException Changed(string how, Exception? inner = null) =>
        new(HistoryBlockReason.SourceChanged, $"The transcript is not the one recorded: {how}", inner);
}
