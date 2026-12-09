using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

public class McpUsageLedgerTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    static readonly DateOnly Day = new(2026, 11, 30);

    readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 30, 15, 0, 0, TimeSpan.Zero));

    static readonly HashSet<string> Declared = ["search_memories", "save_memory", "get_memory", "get_turn"];

    const string SelfHostedEndpoint = "https://ph.example";

    McpUsageLedger Ledger(
            string server = "kcap-memory", string endpoint = HostsSettings.DefaultTelemetry, string? org = null,
            TelemetryEdition edition = TelemetryEdition.None) =>
        new(Config.Root, server, Declared, _time, endpoint, org, edition);

    /// <summary>The first moment <paramref name="day"/> is due.</summary>
    static DateTimeOffset DueAfter(DateOnly day) =>
        new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) + McpUsageLedger.Grace;

    IReadOnlyList<McpToolsDailyEvent> TakeDue(DateOnly today, string endpoint = HostsSettings.DefaultTelemetry) =>
        [.. McpUsageLedger.TakeDue(Config.Root, endpoint, DueAfter(today.AddDays(-1))).Select(r => r.Event)];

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

        var due = TakeDue(Day.AddDays(1));

        await Assert.That(due).IsEquivalentTo([new McpToolsDailyEvent(Day, "kcap-memory", "search_memories", 5, 1, DurationBucket.OneToFiveSeconds)]);
        await Assert.That(SavedFiles).IsEmpty();
    }

    /// <summary>An older build switching usage data off and on again leaves a file with no opt-out count and this ledger
    /// untouched: what was saved before, or counted in a process still running, is dropped rather than sent.</summary>
    [Test]
    public async Task Usage_from_before_an_older_build_switched_usage_data_off_and_on_is_dropped() {
        TelemetryState.SetEnabled(true, Config.Root);
        var saved = Ledger();
        saved.Record("search_memories", ok: true, TimeSpan.Zero);
        saved.Save();
        var running = Ledger();
        running.Record("save_memory", ok: true, TimeSpan.Zero);

        await File.WriteAllTextAsync(Config.Root.Path("telemetry.json"), """{"enabled":true,"notice_shown":true}""");
        running.Save();

        await Assert.That(TakeDue(Day.AddDays(1))).IsEmpty();
        await Assert.That(SavedFiles).IsEmpty();
    }

    [Test]
    public async Task Today_is_not_due() {
        var ledger = Ledger();
        ledger.Record("search_memories", ok: true, TimeSpan.Zero);
        ledger.Save();

        await Assert.That(TakeDue(Day)).IsEmpty();
        await Assert.That(SavedFiles).Count().IsEqualTo(1);
    }

    /// <summary>Running servers save on a timer or on their first call after midnight, so a day is taken only once
    /// every server has had time to put its last calls on disk; taken earlier, those calls would be a second event.</summary>
    [Test]
    public async Task A_past_day_is_not_due_until_the_servers_have_had_time_to_save_it() {
        var ledger = Ledger();
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);
        ledger.Save();

        await Assert.That(McpUsageLedger.TakeDue(Config.Root, HostsSettings.DefaultTelemetry, DueAfter(Day).AddTicks(-1))).IsEmpty();
        await Assert.That(SavedFiles).Count().IsEqualTo(1);
        await Assert.That(McpUsageLedger.TakeDue(Config.Root, HostsSettings.DefaultTelemetry, DueAfter(Day)).Select(r => r.Event.Calls))
            .IsEquivalentTo([1]);
    }

    /// <summary>Tool use recorded for one telemetry host is never sent to another.</summary>
    [Test]
    public async Task Each_endpoint_takes_only_its_own_tool_use() {
        var cloud = Ledger();
        cloud.Record("get_memory", ok: true, TimeSpan.Zero);
        cloud.Save();
        var selfHosted = Ledger(endpoint: SelfHostedEndpoint);
        selfHosted.Record("save_memory", ok: true, TimeSpan.Zero);
        selfHosted.Record("save_memory", ok: true, TimeSpan.Zero);
        selfHosted.Save();

        await Assert.That(TakeDue(Day.AddDays(1), SelfHostedEndpoint).Select(e => (e.Tool, e.Calls))).IsEquivalentTo([("save_memory", 2)]);
        await Assert.That(TakeDue(Day.AddDays(1)).Select(e => (e.Tool, e.Calls))).IsEquivalentTo([("get_memory", 1)]);
    }

    /// <summary>Each rollup keeps the org and edition its calls were recorded under, however many share the day.</summary>
    [Test]
    public async Task Each_org_is_its_own_rollup_carrying_its_org_and_edition() {
        foreach (var (org, edition) in new[] { ("acme", TelemetryEdition.Cloud), ("globex", TelemetryEdition.Cloud), (null, TelemetryEdition.SelfHosted) }) {
            var ledger = Ledger(org: org, edition: edition);
            ledger.Record("get_memory", ok: true, TimeSpan.Zero);
            ledger.Save();
        }

        var due = McpUsageLedger.TakeDue(Config.Root, HostsSettings.DefaultTelemetry, DueAfter(Day));

        await Assert.That(due.Select(r => (r.Org, r.Edition, r.Event.Calls))).IsEquivalentTo([
            ("acme", TelemetryEdition.Cloud, 1), ("globex", TelemetryEdition.Cloud, 1), ((string?)null, TelemetryEdition.SelfHosted, 1),
        ]);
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

        var due = TakeDue(Day.AddDays(1));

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

        var due = TakeDue(Day.AddDays(2));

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

        await Assert.That(TakeDue(Day.AddDays(1)).Single().Calls).IsEqualTo(2);
    }

    /// <summary>The first call of a new UTC day puts the previous day on disk, so a later kill loses at most today.</summary>
    [Test]
    public async Task The_first_call_after_midnight_saves_the_day_before() {
        var ledger = Ledger();
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);
        _time.Advance(TimeSpan.FromHours(10));
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);

        await Assert.That(TakeDue(Day.AddDays(1)).Select(e => (e.Day, e.Calls))).IsEquivalentTo([(Day, 1)]);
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

    /// <summary>A file the opt-out's cleanup missed, such as one written as it ran, is not sent after a later opt-in.</summary>
    [Test]
    public async Task A_file_that_outlived_an_opt_out_is_dropped_when_taken() {
        var ledger = Ledger();
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);
        ledger.Save();
        var saved = SavedFiles.Single();
        var kept  = File.ReadAllText(saved);

        TelemetryState.SetEnabled(false, Config.Root);
        TelemetryState.SetEnabled(true, Config.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
        File.WriteAllText(saved, kept);

        await Assert.That(TakeDue(Day.AddDays(1))).IsEmpty();
        await Assert.That(SavedFiles).IsEmpty();
    }

    /// <summary>A server saves nothing it counted before an opt-in that ended an opt-out, whether the counting began
    /// before the opt-out or during it (with a save in between); one that saw no switch saves as usual.</summary>
    [Test]
    [Arguments("across")]
    [Arguments("during")]
    [Arguments("none")]
    public async Task Calls_counted_across_or_during_an_opt_out_are_dropped(string scenario) {
        var ledger = Ledger();
        if (scenario == "during") {
            TelemetryState.SetEnabled(false, Config.Root);
            ledger.Record("get_memory", ok: true, TimeSpan.Zero);
            ledger.Save();
            ledger.Record("get_memory", ok: true, TimeSpan.Zero);
            TelemetryState.SetEnabled(true, Config.Root);
        } else {
            ledger.Record("get_memory", ok: true, TimeSpan.Zero);
            if (scenario == "across") {
                TelemetryState.SetEnabled(false, Config.Root);
                ledger.Record("get_memory", ok: true, TimeSpan.Zero);
                TelemetryState.SetEnabled(true, Config.Root);
            }
        }

        ledger.Save();

        await Assert.That(SavedFiles.Count()).IsEqualTo(scenario == "none" ? 1 : 0);
    }

    /// <summary>A taker killed between claiming a file and deleting it, or a writer killed mid-write, leaves debris
    /// that the next take of a due day sweeps once it is older than the grace period; the emptied day goes too.</summary>
    [Test]
    public async Task Stale_claims_and_partial_writes_are_swept_from_a_due_day() {
        var dir   = Path.Combine(McpUsageLedger.DirectoryName, "default", "2026-11-30");
        var stale = new[] {
            Config.CreateFile(Path.Combine(dir, "kcap-memory-1-x.json.abc.taking"), "{}"),
            Config.CreateFile(Path.Combine(dir, "kcap-memory-1-y.json.def.tmp"), "{"),
        };
        foreach (var file in stale) File.SetLastWriteTimeUtc(file, DateTime.UtcNow - McpUsageLedger.Grace - TimeSpan.FromMinutes(1));

        McpUsageLedger.TakeDue(Config.Root, HostsSettings.DefaultTelemetry, DateTimeOffset.UtcNow);

        await Assert.That(stale.Where(File.Exists)).IsEmpty();
        await Assert.That(Directory.Exists(Config.PathTo(dir))).IsFalse();
    }

    /// <summary>A file claimed just now keeps its old write time; the claim's own time, not the file's, keeps another
    /// taker's sweep from deleting it before it is read. A claim made longer ago than the grace period is swept.</summary>
    [Test]
    [Arguments(0, true)]
    [Arguments(1, false)]
    public async Task A_claim_is_swept_by_when_it_was_made(int gracesAgo, bool kept) {
        var ledger = Ledger();
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);
        ledger.Save();
        var saved = SavedFiles.Single();
        File.SetLastWriteTimeUtc(saved, DateTime.UtcNow.AddDays(-2));
        var now = DateTimeOffset.UtcNow;

        var claimed = McpUsageLedger.Claim(saved, now - gracesAgo * (McpUsageLedger.Grace + TimeSpan.FromMinutes(1)))!;
        McpUsageLedger.TakeDue(Config.Root, HostsSettings.DefaultTelemetry, now);

        await Assert.That(File.Exists(claimed)).IsEqualTo(kept);
    }

    /// <summary>Two takers of one due day lose nothing: what one has claimed is left to it while the other takes the
    /// rest, and every call is counted once between them.</summary>
    [Test]
    public async Task Concurrent_takers_lose_no_counts() {
        var first = Ledger();
        first.Record("get_memory", ok: true, TimeSpan.Zero);
        first.Save();
        var second = Ledger();
        second.Record("get_memory", ok: true, TimeSpan.Zero);
        second.Save();
        foreach (var file in SavedFiles) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        var now = DateTimeOffset.UtcNow;

        var held  = McpUsageLedger.Claim(SavedFiles.First(), now)!;
        var taken = McpUsageLedger.TakeDue(Config.Root, HostsSettings.DefaultTelemetry, now);

        await Assert.That(taken.Single().Event.Calls).IsEqualTo(1);
        await Assert.That(File.ReadAllText(held)).Contains("get_memory");
    }

    [Test]
    public async Task A_corrupt_file_is_deleted_and_skipped() {
        var ledger = Ledger();
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);
        ledger.Save();
        var corrupt = Config.CreateFile(Path.Combine(McpUsageLedger.DirectoryName, "default", "2026-11-30", "kcap-memory-1-x.json"), "{\"server\":3,");

        var due = TakeDue(Day.AddDays(1));

        await Assert.That(due.Single().Calls).IsEqualTo(1);
        await Assert.That(File.Exists(corrupt)).IsFalse();
    }

    [Test]
    public async Task A_tool_outside_the_declared_list_is_saved_as_other() {
        var ledger = Ledger();
        ledger.Record("/home/someone/secret", ok: true, TimeSpan.Zero);
        ledger.Save();

        await Assert.That(File.ReadAllText(SavedFiles.Single())).DoesNotContain("secret");
        await Assert.That(TakeDue(Day.AddDays(1)).Single().Tool).IsEqualTo("other");
    }

    /// <summary>Runs taking the same day at once send it as one event per tool, counting each call once.</summary>
    [Test]
    public async Task Concurrent_takers_send_one_event_counting_each_call_once() {
        for (var i = 0; i < 40; i++) {
            var ledger = Ledger();
            ledger.Record("get_memory", ok: true, TimeSpan.Zero);
            ledger.Save();
        }

        var takers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => TakeDue(Day.AddDays(1)))));

        await Assert.That(takers.SelectMany(t => t).Select(e => e.Calls)).IsEquivalentTo([40]);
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
        await Assert.That(TakeDue(Day)).IsEmpty();
}
