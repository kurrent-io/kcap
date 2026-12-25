using System.Text;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Recording.History;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Recording.Tests.Unit.History;

public class SourceReaderTests {
    [TempDir] public required TempDir Tmp { get; init; }

    static readonly string[] Texts = [
        "{\"a\":1}\n{\"b\":2}\n{\"c\":3}\n",
        "{\"a\":1}\r\n\r\n{\"b\":2}\r\n",
        "\n\n  \n{\"a\":1}\n\n",
        "{\"a\":1}\r{\"b\":2}\n{\"c\":3}\r\r\n{\"d\":4}\n",
        "\uFEFF{\"a\":1}\n{\"b\":2}\n",
        "{\"a\":\"æøå 漢字 🦊\"}\n{\"b\":\"\u2028\"}\n",
    ];

    public static IEnumerable<(int Text, int Lines, int Bytes)> Cuts() =>
        from text in Enumerable.Range(0, Texts.Length) from lines in (int[])[1, 2, 100] from bytes in (int[])[1, 9, 4096] select (text, lines, bytes);

    /// <summary>Ids are derived from line numbers, and every other reader of a transcript counts them as StreamReader
    /// does.</summary>
    [Test]
    [MethodDataSource(nameof(Cuts))]
    public async Task Lines_are_numbered_as_a_stream_reader_numbers_them(int text, int lines, int bytes) {
        var path     = Tmp.CreateFile("t.jsonl", Texts[text]);
        var expected = new List<(int, string)>();

        using (var whole = new StreamReader(path)) {
            for (var number = 0; whole.ReadLine() is { } line; number++)
                if (!string.IsNullOrWhiteSpace(line)) expected.Add((number, line));
        }

        var (read, cursor) = await ReadAll(new() { MaxLines = lines, MaxBytes = bytes }, path, SourceCursor.Start);

        await Assert.That(read).IsEquivalentTo(expected, CollectionOrdering.Matching);
        await Assert.That(cursor.Offset).IsEqualTo(new FileInfo(path).Length);
    }

    [Test]
    public async Task A_resume_reads_what_is_new_and_the_two_fingerprints() {
        var path = Tmp.CreateFile("t.jsonl", string.Concat(Enumerable.Range(0, 50_000).Select(i => $"{{\"line\":{i}}}\n")));
        var whole  = await new SourceReader { MaxLines = int.MaxValue, MaxBytes = int.MaxValue }.ReadAsync(path, SourceCursor.Start, final: false, CancellationToken.None);
        var cursor = whole.After(whole.Lines.Count);
        await File.AppendAllTextAsync(path, "{\"new\":1}\n");

        long bytes = 0;
        var chunk = await new SourceReader(p => new CountingFileStream(p, n => bytes += n)).ReadAsync(path, cursor, final: false, CancellationToken.None);

        await Assert.That(chunk.Lines.Single()).IsEqualTo(new(50_000, cursor.Offset, "{\"new\":1}"));
        await Assert.That(bytes).IsEqualTo(2 * SourceReader.FingerprintLength + 10);
    }

    [Test]
    public async Task A_last_line_without_its_newline_waits_for_the_end() {
        var path   = Tmp.CreateFile("t.jsonl", "{\"a\":1}\n{\"b\":2}");
        var reader = new SourceReader();

        var growing = await reader.ReadAsync(path, SourceCursor.Start, final: false, CancellationToken.None);
        await Assert.That(growing.Lines.Select(l => l.Text)).IsEquivalentTo(["{\"a\":1}"]);
        await Assert.That(growing.Partial).IsTrue();

        var ended = await reader.ReadAsync(path, growing.After(1), final: true, CancellationToken.None);
        await Assert.That(ended.Lines.Single()).IsEqualTo(new(1, 8, "{\"b\":2}"));

        // The newline it lacked is not a line of its own.
        await File.AppendAllTextAsync(path, "\n{\"c\":3}\n");
        var next = await reader.ReadAsync(path, ended.After(1), final: false, CancellationToken.None);
        await Assert.That(next.Lines.Select(l => (l.Number, l.Text))).IsEquivalentTo([(2, "{\"c\":3}")]);
    }

    [Test]
    public async Task A_last_line_cut_short_is_never_taken() {
        var path  = Tmp.CreateFile("t.jsonl", "{\"a\":1}\n{\"b\":");
        var chunk = await new SourceReader().ReadAsync(path, SourceCursor.Start, final: true, CancellationToken.None);

        await Assert.That(chunk.Lines.Select(l => l.Text)).IsEquivalentTo(["{\"a\":1}"]);
        await Assert.That(chunk.After(1).Offset).IsEqualTo(8);
    }

    [Test]
    [Arguments("\uFEFF{\"a\":1}")]
    [Arguments("\uFEFF{\"a\":1}\r")]
    [Arguments("{\"a\":1}\r{\"b\":2}")]
    [Arguments("{\"a\":1}\r{\"b\":2}\r")]
    [Arguments("{\"a\":1}\r\n{\"b\":2}\r")]
    public async Task What_the_file_ends_in_is_read_at_the_end(string text) {
        var path     = Tmp.CreateFile("t.jsonl", text);
        var expected = File.ReadAllLines(path);
        var reader   = new SourceReader();

        var (lines, cursor) = await ReadAll(reader, path, SourceCursor.Start);
        var ended           = await reader.ReadAsync(path, cursor, final: true, CancellationToken.None);
        lines.AddRange(ended.Lines.Select(line => (line.Number, line.Text)));

        await Assert.That(lines).IsEquivalentTo(expected.Index(), CollectionOrdering.Matching);

        // However the last line's terminator arrives, it adds no line of its own.
        await File.AppendAllTextAsync(path, "\n{\"new\":1}\n");
        var next = await reader.ReadAsync(path, ended.After(ended.Lines.Count), final: false, CancellationToken.None);
        await Assert.That(next.Lines.Select(line => (line.Number, line.Text))).IsEquivalentTo([(expected.Length, "{\"new\":1}")]);
    }

    /// <summary>The newline a recorded line was still owed is no line to read, so the read goes on to the one after it.</summary>
    [Test]
    [Arguments("\n")]
    [Arguments("\r\n")]
    public async Task A_long_line_after_a_late_newline_is_read_whole(string newline) {
        var path   = Tmp.CreateFile("t.jsonl", "{\"a\":1}");
        var reader = new SourceReader { MaxBytes = 4 };
        var ended  = await reader.ReadAsync(path, SourceCursor.Start, final: true, CancellationToken.None);
        var longer = $"{{\"b\":\"{new string('x', 200)}\"}}";

        await File.AppendAllTextAsync(path, $"{newline}{longer}\n");
        var next = await reader.ReadAsync(path, ended.After(1), final: false, CancellationToken.None);

        await Assert.That(next.Lines.Select(line => (line.Number, line.Text))).IsEquivalentTo([(1, longer)]);
    }

    [Test]
    public async Task A_cursor_that_would_go_unchecked_is_refused() {
        var path   = Tmp.CreateFile("t.jsonl", "{\"a\":1}\n{\"b\":2}\n");
        var reader = new SourceReader();
        var cursor = (await reader.ReadAsync(path, SourceCursor.Start, final: false, CancellationToken.None)).After(1);

        SourceCursor[] damaged = [
            cursor with { HeadHash = null }, cursor with { TailHash = null }, cursor with { TailLength = 0, TailHash = null }, cursor with { NextLine = 0 }, cursor with { Offset = 0 },
            cursor with { Offset = -1 },
        ];

        foreach (var bad in damaged) {
            var error = await Assert.That(async () => await reader.ReadAsync(path, bad, final: false, CancellationToken.None)).Throws<HistoryException>();
            await Assert.That(error!.Reason).IsEqualTo(HistoryBlockReason.CheckpointUnusable).Because($"{bad}");
        }
    }

    [Test]
    public async Task A_recorded_last_line_that_grew_is_a_change() {
        var path  = Tmp.CreateFile("t.jsonl", "1");
        var ended = await new SourceReader().ReadAsync(path, SourceCursor.Start, final: true, CancellationToken.None);
        var taken = ended.After(1) with { Unterminated = true };
        await File.AppendAllTextAsync(path, "2\n");

        await Assert.That(async () => await new SourceReader().ReadAsync(path, taken, final: false, CancellationToken.None))
            .Throws<HistoryException>().And.Member(e => e.Reason, reason => reason.IsEqualTo(HistoryBlockReason.SourceChanged));
    }

    [Test]
    public async Task A_transcript_in_another_encoding_is_refused() {
        var path = Tmp.PathTo("t.jsonl");
        await File.WriteAllTextAsync(path, "{\"a\":1}\n", Encoding.Unicode);

        await Assert.That(async () => await new SourceReader().ReadAsync(path, SourceCursor.Start, final: false, CancellationToken.None))
            .Throws<HistoryException>().And.Member(e => e.Reason, reason => reason.IsEqualTo(HistoryBlockReason.SourceUnreadable));
    }

    [Test]
    public async Task A_transcript_not_written_yet_is_nothing_to_read() {
        var chunk = await new SourceReader().ReadAsync(Tmp.PathTo("none.jsonl"), SourceCursor.Start, final: true, CancellationToken.None);

        await Assert.That(chunk.IsEmpty).IsTrue();
    }

    /// <summary>Through every cursor there is on the way, so each has to pass its own fingerprints.</summary>
    static async Task<(List<(int, string)> Lines, SourceCursor Cursor)> ReadAll(SourceReader reader, string path, SourceCursor cursor) {
        List<(int, string)> lines = [];

        while (true) {
            var chunk = await reader.ReadAsync(path, cursor, final: false, CancellationToken.None);
            if (chunk.IsEmpty) return (lines, cursor);

            for (var count = 0; count <= chunk.Lines.Count; count++) {
                var rest = await reader.ReadAsync(path, chunk.After(count), final: false, CancellationToken.None);
                await Assert.That(rest.From).IsEqualTo(chunk.After(count));
            }

            lines.AddRange(chunk.Lines.Select(line => (line.Number, line.Text)));
            cursor = chunk.After(chunk.Lines.Count);
        }
    }
}
