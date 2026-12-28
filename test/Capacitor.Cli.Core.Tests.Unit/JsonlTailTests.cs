using System.Text;

namespace Capacitor.Cli.Core.Tests.Unit;

public class JsonlTailTests {
    [TempDir] public required TempDir Tmp { get; init; }

    [Test]
    public async Task Complete_lines_are_delivered_once_and_a_partial_final_line_is_held() {
        var path = Tmp.CreateFile("t.jsonl", "{\"a\":1}\n{\"b\":2}\n{\"c\":");
        var tail = new JsonlTail(path);

        var first = tail.ReadAppended();
        await Assert.That(first.Status).IsEqualTo(TailStatus.Ok);
        await Assert.That(first.Lines).IsEquivalentTo(new[] { "{\"a\":1}", "{\"b\":2}" });
        await Assert.That(first.SnapshotLength).IsEqualTo(new FileInfo(path).Length);
        await Assert.That(first.SnapshotLength!.Value).IsGreaterThan(tail.Cursor);

        var second = tail.ReadAppended();
        await Assert.That(second.Lines).IsEmpty();
        await Assert.That(second.SnapshotLength).IsEqualTo(first.SnapshotLength);

        File.AppendAllText(path, "3}\n");
        var third = tail.ReadAppended();
        await Assert.That(third.Lines).IsEquivalentTo(new[] { "{\"c\":3}" });
    }

    [Test]
    public async Task Crlf_is_stripped_and_blank_lines_are_skipped() {
        var path = Tmp.CreateFile("t.jsonl", "{\"a\":1}\r\n\n   \n{\"b\":2}\r\n");
        var read = new JsonlTail(path).ReadAppended();

        await Assert.That(read.Lines).IsEquivalentTo(new[] { "{\"a\":1}", "{\"b\":2}" });
        await Assert.That(read.LineStartOffsets).IsEquivalentTo(new long[] { 0, 14 });
    }

    [Test]
    public async Task Line_offsets_count_utf8_bytes_and_remain_absolute_across_reads() {
        var path = Tmp.CreateFile("offsets.jsonl", "é\r\n\n");
        var tail = new JsonlTail(path);
        await Assert.That(tail.ReadAppended().LineStartOffsets).IsEquivalentTo(new long[] { 0 });
        File.AppendAllText(path, "ok\n");
        await Assert.That(tail.ReadAppended().LineStartOffsets).IsEquivalentTo(new long[] { 5 });
    }

    [Test]
    public async Task Length_regression_resets_and_rereads_from_zero() {
        var path = Tmp.CreateFile("t.jsonl", "{\"a\":1}\n{\"b\":2}\n");
        var tail = new JsonlTail(path);
        tail.ReadAppended();

        File.WriteAllText(path, "{\"z\":9}\n");
        var read = tail.ReadAppended();

        await Assert.That(read.Status).IsEqualTo(TailStatus.Reset);
        await Assert.That(read.Lines).IsEquivalentTo(new[] { "{\"z\":9}" });
        await Assert.That(tail.Cursor).IsEqualTo(8);
    }

    [Test]
    public async Task Verified_continuity_preserves_the_stamp_on_append_and_resets_on_rewrite() {
        var path = Tmp.CreateFile("continuity.jsonl", "{\"a\":1}\n");
        var tail = new JsonlTail(path);
        var first = tail.ReadAppended(verifyContinuity: true);

        File.AppendAllText(path, "{\"b\":2}\n");
        var appended = tail.ReadAppended(verifyContinuity: true);
        await Assert.That(first.SourceStamp).IsNotNull();
        await Assert.That(appended.SourceStamp).IsEqualTo(first.SourceStamp);
        await Assert.That(appended.Lines).IsEquivalentTo(new[] { "{\"b\":2}" });

        File.WriteAllText(path, "{\"c\":3}\n{\"d\":4}\n");
        var replacement = tail.ReadAppended(verifyContinuity: true);
        await Assert.That(replacement.Status).IsEqualTo(TailStatus.Reset);
        await Assert.That(replacement.SourceStamp).IsNotNull();
        await Assert.That(replacement.SourceStamp).IsNotEqualTo(first.SourceStamp);
        await Assert.That(replacement.Lines).IsEquivalentTo(new[] { "{\"c\":3}", "{\"d\":4}" });
    }

    [Test]
    public async Task Verified_continuity_follows_short_appends_and_notices_a_rewrite_of_the_last_one() {
        var path = Tmp.CreateFile("short-appends.jsonl", "{\"head\":\"" + new string('h', 150) + "\"}\n");
        var tail = new JsonlTail(path);
        tail.ReadAppended(verifyContinuity: true);
        foreach (var n in new[] { 1, 2, 3 }) {
            File.AppendAllText(path, $"{{\"n\":{n}}}\n");
            var appended = tail.ReadAppended(verifyContinuity: true);
            await Assert.That(appended.Status).IsEqualTo(TailStatus.Ok);
            await Assert.That(appended.Lines).IsEquivalentTo(new[] { $"{{\"n\":{n}}}" });
        }

        var text = File.ReadAllText(path);
        File.WriteAllText(path, text[..^8] + "{\"n\":9}\n");
        var rewritten = tail.ReadAppended(verifyContinuity: true);
        await Assert.That(rewritten.Status).IsEqualTo(TailStatus.Reset);
    }

    [Test]
    public async Task Missing_file_is_reported_then_read_once_it_appears() {
        var path = Tmp.PathTo("later.jsonl");
        var tail = new JsonlTail(path);

        await Assert.That(tail.ReadAppended().Status).IsEqualTo(TailStatus.Missing);

        File.WriteAllText(path, "{\"a\":1}\n");
        var read = tail.ReadAppended();
        await Assert.That(read.Status).IsEqualTo(TailStatus.Ok);
        await Assert.That(read.Lines).IsEquivalentTo(new[] { "{\"a\":1}" });
    }

    [Test]
    public async Task A_transient_failure_keeps_the_cursor_and_the_next_read_succeeds() {
        var path = Tmp.CreateFile("t.jsonl", "{\"a\":1}\n");
        var tail = new JsonlTail(path);
        tail.ReadAppended();

        // A directory in the file's place is the one failure every OS reports as neither
        // FileNotFound nor DirectoryNotFound when opened for read.
        File.Delete(path);
        Directory.CreateDirectory(path);
        var failed = tail.ReadAppended();
        await Assert.That(failed.Status).IsEqualTo(TailStatus.Failed);
        await Assert.That(failed.Failure).IsNotNull();
        await Assert.That(tail.Cursor).IsEqualTo(8);

        Directory.Delete(path);
        File.WriteAllText(path, "{\"a\":1}\n{\"b\":2}\n");
        var read = tail.ReadAppended();
        await Assert.That(read.Status).IsEqualTo(TailStatus.Ok);
        await Assert.That(read.Lines).IsEquivalentTo(new[] { "{\"b\":2}" });
    }

    /// Pins that a failure never spends a truncation: a Failed read leaves the cursor exactly
    /// where it started, so the shorter file is still a regression to the next successful read,
    /// which reports Reset and delivers the new content once rather than appending it.
    [Test]
    public async Task A_failure_between_a_truncation_and_its_reset_still_reports_the_reset() {
        var path = Tmp.CreateFile("t.jsonl", "{\"a\":1}\n{\"b\":2}\n");
        var tail = new JsonlTail(path);
        tail.ReadAppended();
        await Assert.That(tail.Cursor).IsEqualTo(16);

        File.Delete(path);
        Directory.CreateDirectory(path);
        await Assert.That(tail.ReadAppended().Status).IsEqualTo(TailStatus.Failed);
        await Assert.That(tail.Cursor).IsEqualTo(16);

        Directory.Delete(path);
        File.WriteAllText(path, "{\"z\":9}\n");
        var read = tail.ReadAppended();

        await Assert.That(read.Status).IsEqualTo(TailStatus.Reset);
        await Assert.That(read.Lines).IsEquivalentTo(new[] { "{\"z\":9}" });
        await Assert.That(tail.Cursor).IsEqualTo(8);
    }

    [Test]
    public async Task Reads_a_file_another_handle_holds_open_for_writing() {
        var path = Tmp.PathTo("live.jsonl");
        await using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        writer.Write(Encoding.UTF8.GetBytes("{\"a\":1}\n"));
        writer.Flush();

        var read = new JsonlTail(path).ReadAppended();

        await Assert.That(read.Status).IsEqualTo(TailStatus.Ok);
        await Assert.That(read.Lines).IsEquivalentTo(new[] { "{\"a\":1}" });
    }

    [Test]
    public async Task Split_consumes_only_through_the_last_newline() {
        var bytes = Encoding.UTF8.GetBytes("x\ny\nzz");
        var lines = JsonlTail.SplitCompleteLines(bytes, out var consumed);

        await Assert.That(lines).IsEquivalentTo(new[] { "x", "y" });
        await Assert.That(consumed).IsEqualTo(4);
    }
}
