using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Recording.History;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Tests.Unit.History;

/// <summary>A resume costs what is new, however long the transcript is. <c>KCAP_HISTORY_PREFIX_MB=200</c> runs it at the
/// size of a long Codex session; with <c>--output Detailed</c> it prints what it measured.</summary>
[NotInParallel]
public class LongTranscriptTests {
    const int LiveLines = 100;

    [TempDir] public required TempDir Tmp { get; init; }

    static long PrefixBytes =>
        1024L * 1024 * (int.TryParse(Environment.GetEnvironmentVariable("KCAP_HISTORY_PREFIX_MB"), CultureInfo.InvariantCulture, out var mb) ? mb : 8);

    [Test]
    public async Task A_restart_reads_only_what_is_new_and_still_knows_the_waiting_search() {
        var rollout = new CodexRollout();
        var path    = Tmp.CreateFile("t.jsonl");
        rollout.Grow(path, PrefixBytes);
        await File.AppendAllTextAsync(path, CodexRollout.SearchEnd("ws_waiting") + "\n");
        var prefix = new FileInfo(path).Length;

        using var machine = new HistoryMachine();
        var clock = Stopwatch.StartNew();
        await Assert.That((await machine.RecordAsync(path)).Blocked).IsNull();
        Measured("recorded", $"{prefix / 1e6:F0} MB, {rollout.Turns} turns in {clock.Elapsed.TotalSeconds:F1} s ({prefix / 1e6 / clock.Elapsed.TotalSeconds:F1} MB/s)");
        Measured("on disk", $"{DiskBytes(machine) / 1e6:F1} MB, {(double)DiskBytes(machine) / prefix:F2} of the transcript");

        var before = await CountAsync(machine);
        await File.AppendAllTextAsync(path, CodexRollout.SearchCall + "\n");

        long read = 0;
        var  opens = 0;
        machine.Reader = new(p => {
            opens++;

            return new CountingFileStream(p, n => read += n);
        });

        clock.Restart();
        var resumed = machine.Recorder(path);
        await resumed.StepAsync(final: false, CancellationToken.None);
        Measured("resume", $"{read} bytes of the transcript in {clock.Elapsed.TotalMilliseconds:F0} ms");

        await Assert.That(opens).IsEqualTo(1);
        await Assert.That(read).IsEqualTo(2 * SourceReader.FingerprintLength + CodexRollout.SearchCall.Length + 1);

        var added = await machine.Store().ReadAsync(HistoryMachine.Session, before, CancellationToken.None).Select(e => e.Event).ToListAsync();
        await Assert.That(added.Select(e => e.Type)).IsEquivalentTo([CanonicalEventTypes.AssistantToolCallsGenerated, CanonicalEventTypes.ToolResultReceived], CollectionOrdering.Matching);
        foreach (var e in added) await Assert.That(e.Payload.GetRawText()).Contains("\"ws_waiting\"");

        // A session being written: one line, one commit.
        var live = Enumerable.Range(0, LiveLines / 10).SelectMany(_ => rollout.NextTurn()).Take(LiveLines).ToArray();
        var took = new List<double>();

        foreach (var line in live) {
            await File.AppendAllTextAsync(path, line + "\n");
            clock.Restart();
            await resumed.StepAsync(final: false, CancellationToken.None);
            took.Add(clock.Elapsed.TotalMilliseconds);
        }

        took.Sort();
        Measured("one line", $"median {took[LiveLines / 2]:F1} ms, slowest {took[^1]:F1} ms");
        await Assert.That(resumed.Checkpoint!.Cursor.Offset).IsEqualTo(new FileInfo(path).Length);

        // What a projection of the transcript says is what the store still says without it.
        var expected = Projected(path);
        File.Delete(path);
        clock.Restart();
        var replayed = await DigestAsync(machine);
        Measured("replay", $"{replayed.Events} events in {clock.Elapsed.TotalSeconds:F1} s");

        await Assert.That(replayed).IsEqualTo(expected);
    }

    static (int Events, string Digest) Projected(string path) {
        var start      = new SourceCheckpoint(Guid.Empty, 0, 0, -1, SourceCursor.Start, 0, new Dictionary<string, string>(), default);
        var projection = HistoryProjection.Restore(HistorySource.Of("codex", HistoryMachine.Session, null), start)!;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var events     = 0;
        var number     = 0;
        var receivedAt = DateTimeOffset.UnixEpoch;

        foreach (var line in File.ReadLines(path)) {
            foreach (var e in projection.Project(line, number, receivedAt, () => null)) {
                hash.AppendData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(e)));
                events++;
            }

            number++;
        }

        return (events, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    static async Task<(int Events, string Digest)> DigestAsync(HistoryMachine machine) {
        using var hash   = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var       events = 0;

        await foreach (var recorded in machine.Store().ReadAsync(HistoryMachine.Session, 0, CancellationToken.None)) {
            hash.AppendData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(recorded.Event)));
            events++;
        }

        return (events, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    static async Task<int> CountAsync(HistoryMachine machine) =>
        await machine.Store().ReadAsync(HistoryMachine.Session, 0, CancellationToken.None).CountAsync();

    static long DiskBytes(HistoryMachine machine) =>
        Directory.EnumerateFiles(Path.GetDirectoryName(machine.Database())!).Sum(file => new FileInfo(file).Length);

    static void Measured(string what, string value) => TestContext.Current!.Output.WriteLine($"{what}: {value}");
}
