using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

public class McpUsageLedgerTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    static readonly DateOnly Day = new(2026, 11, 30);

    readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 30, 15, 0, 0, TimeSpan.Zero));

    static readonly HashSet<string> Declared = ["search_memories", "save_memory", "get_memory", "get_turn"];

    McpUsageLedger Ledger(string server = "kcap-memory") => new(Config.Root, server, Declared, _time);

    string LedgerDirectory => Config.PathTo(McpUsageLedger.DirectoryName);

    IEnumerable<string> SavedFiles => Directory.Exists(LedgerDirectory)
        ? Directory.EnumerateFiles(LedgerDirectory, "*", SearchOption.AllDirectories)
        : [];

    [Test]
    public async Task A_past_day_from_several_processes_is_sent_as_one_event_per_tool_and_then_deleted() {
        var first = Ledger();
        first.Record("search_memories", ok: true, TimeSpan.FromMilliseconds(100));
        first.Record("search_memories", ok: false, TimeSpan.FromSeconds(2));
        first.Record("search_memories", ok: true, TimeSpan.FromSeconds(3));
        first.Save();

        var second = Ledger();
        second.Record("search_memories", ok: true, TimeSpan.FromMilliseconds(10));
        second.Record("search_memories", ok: true, TimeSpan.FromSeconds(4));
        second.Save();

        var due = McpUsageLedger.TakeDue(Config.Root, Day.AddDays(1));

        await Assert.That(due).IsEquivalentTo([new McpToolsDailyEvent(Day, "kcap-memory", "search_memories", 5, 1, DurationBucket.OneToFiveSeconds)]);
        await Assert.That(SavedFiles).IsEmpty();
    }

    [Test]
    public async Task Today_is_not_due() {
        var ledger = Ledger();
        ledger.Record("search_memories", ok: true, TimeSpan.Zero);
        ledger.Save();

        await Assert.That(McpUsageLedger.TakeDue(Config.Root, Day)).IsEmpty();
        await Assert.That(SavedFiles).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Each_server_and_tool_is_its_own_event() {
        var memory = Ledger();
        memory.Record("search_memories", ok: true, TimeSpan.Zero);
        memory.Record("save_memory", ok: true, TimeSpan.Zero);
        memory.Save();
        var sessions = Ledger("kcap-sessions");
        sessions.Record("get_turn", ok: false, TimeSpan.Zero);
        sessions.Save();

        var due = McpUsageLedger.TakeDue(Config.Root, Day.AddDays(1));

        await Assert.That(due.Select(e => (e.Server, e.Tool, e.Calls, e.Errors))).IsEquivalentTo([
            ("kcap-memory", "save_memory", 1, 0), ("kcap-memory", "search_memories", 1, 0), ("kcap-sessions", "get_turn", 1, 1),
        ]);
    }

    /// <summary>Calls on either side of midnight belong to the day each was made.</summary>
    [Test]
    public async Task A_ledger_that_spans_midnight_files_each_call_under_its_own_day() {
        var ledger = Ledger();
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);
        _time.Advance(TimeSpan.FromHours(10));
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);
        ledger.Save();

        var due = McpUsageLedger.TakeDue(Config.Root, Day.AddDays(2));

        await Assert.That(due.Select(e => (e.Day, e.Calls))).IsEquivalentTo([(Day, 1), (Day.AddDays(1), 2)]);
    }

    /// <summary>Saving twice writes only what was recorded since the first save, so nothing is counted twice.</summary>
    [Test]
    public async Task A_second_save_adds_only_the_calls_since_the_first() {
        var ledger = Ledger();
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);
        ledger.Save();
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);
        ledger.Save();
        ledger.Save();

        await Assert.That(McpUsageLedger.TakeDue(Config.Root, Day.AddDays(1)).Single().Calls).IsEqualTo(2);
    }

    /// <summary>The first call of a new UTC day puts the previous day on disk, so a later kill loses at most today.</summary>
    [Test]
    public async Task The_first_call_after_midnight_saves_the_day_before() {
        var ledger = Ledger();
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);
        _time.Advance(TimeSpan.FromHours(10));
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);

        await Assert.That(McpUsageLedger.TakeDue(Config.Root, Day.AddDays(1)).Select(e => (e.Day, e.Calls))).IsEquivalentTo([(Day, 1)]);
    }

    /// <summary>A server still running across an opt-out must not recreate what the opt-out deleted.</summary>
    [Test]
    public async Task Nothing_is_saved_once_the_device_has_opted_out() {
        var ledger = Ledger();
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);
        TelemetryState.SetEnabled(false, Config.Root);

        ledger.Save();
        TelemetryState.SetEnabled(true, Config.Root);
        ledger.Save();

        await Assert.That(SavedFiles).IsEmpty();
    }

    [Test]
    public async Task A_corrupt_file_is_deleted_and_skipped() {
        var ledger = Ledger();
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);
        ledger.Save();
        var corrupt = Config.CreateFile(Path.Combine(McpUsageLedger.DirectoryName, "2026-11-30", "kcap-memory-1-x.json"), "{\"server\":3,");

        var due = McpUsageLedger.TakeDue(Config.Root, Day.AddDays(1));

        await Assert.That(due.Single().Calls).IsEqualTo(1);
        await Assert.That(File.Exists(corrupt)).IsFalse();
    }

    [Test]
    public async Task A_tool_outside_the_declared_list_is_saved_as_other() {
        var ledger = Ledger();
        ledger.Record("/home/someone/secret", ok: true, TimeSpan.Zero);
        ledger.Save();

        await Assert.That(File.ReadAllText(SavedFiles.Single())).DoesNotContain("secret");
        await Assert.That(McpUsageLedger.TakeDue(Config.Root, Day.AddDays(1)).Single().Tool).IsEqualTo("other");
    }

    /// <summary>Two runs taking the same day at once send each file once between them.</summary>
    [Test]
    public async Task Concurrent_takers_send_each_call_once() {
        for (var i = 0; i < 40; i++) {
            var ledger = Ledger();
            ledger.Record("get_memory", ok: true, TimeSpan.Zero);
            ledger.Save();
        }

        var takers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => McpUsageLedger.TakeDue(Config.Root, Day.AddDays(1)))));

        await Assert.That(takers.SelectMany(t => t).Sum(e => e.Calls)).IsEqualTo(40);
        await Assert.That(SavedFiles).IsEmpty();
    }

    [Test]
    public async Task The_rollup_is_stamped_at_the_last_second_of_its_day() =>
        await Assert.That(new McpToolsDailyEvent(Day, "kcap-memory", "get_memory", 1, 0, DurationBucket.UnderOneSecond).Timestamp)
            .IsEqualTo(new DateTimeOffset(2026, 11, 30, 23, 59, 59, TimeSpan.Zero));

    [Test]
    public async Task Counts_beyond_the_declared_bound_are_capped() =>
        await Assert.That(new McpToolsDailyEvent(Day, "kcap-memory", "get_memory", int.MaxValue, 0, DurationBucket.UnderOneSecond)
                .Properties()["calls"]!.GetValue<int>())
            .IsEqualTo(McpToolsDailyEvent.MaxCount);

    [Test]
    public async Task Nothing_to_take_when_no_server_ever_saved() =>
        await Assert.That(McpUsageLedger.TakeDue(Config.Root, Day)).IsEmpty();
}
