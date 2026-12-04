using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Telemetry;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

public class TelemetrySpoolTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    static TelemetryEvent Event(string name) =>
        new(name, new JsonObject { ["source"] = "cli" }, DateTimeOffset.UnixEpoch);

    /// <summary>What an older build parked under the spool name it used is never sent to this build's
    /// project, but an opt-out still deletes it.</summary>
    [Test]
    public async Task New_builds_spool_to_their_own_file() {
        var legacy = Config.CreateFile("telemetry-spool.jsonl", "{\"event\":\"cli_command\",\"timestamp\":\"1970-01-01T00:00:00+00:00\",\"properties\":{}}\n");
        var spool  = TelemetrySpool.For(Config.Root);

        spool.Append([Event("first_run")], 0);
        TelemetrySpool.For(Config.Root, "https://ph.example").Append([Event("first_run")], 0);

        await Assert.That(File.Exists(Config.PathTo("telemetry-events.jsonl"))).IsTrue();
        await Assert.That(Directory.EnumerateFiles(Config.Directory, "telemetry-events-*.jsonl")).IsNotEmpty();
        await Assert.That(spool.DrainAll(0).Select(e => e.Name)).IsEquivalentTo(["first_run"]);

        spool.Clear();
        await Assert.That(File.Exists(legacy)).IsTrue();

        TelemetrySpool.ClearAll(Config.Root);
        await Assert.That(File.Exists(legacy)).IsFalse();
        await Assert.That(Directory.EnumerateFiles(Config.Directory, "telemetry-*.jsonl")).IsEmpty();
    }

    /// <summary>An opt-out also deletes the MCP tool use waiting for its day to end.</summary>
    [Test]
    public async Task Clearing_all_deletes_the_saved_mcp_tool_use() {
        var ledger = new McpUsageLedger(Config.Root, "kcap-memory", new HashSet<string> { "get_memory" }, TimeProvider.System);
        ledger.Record("get_memory", ok: true, TimeSpan.Zero);
        ledger.Save();

        TelemetrySpool.ClearAll(Config.Root);

        await Assert.That(Directory.Exists(Config.PathTo(McpUsageLedger.DirectoryName))).IsFalse();
    }

    [Test]
    public async Task Drain_of_missing_file_is_empty() {
        using var tmp = TempDir.WithPathTo("telemetry-spool.jsonl", out var spoolPath);
        var spool = new TelemetrySpool(spoolPath);

        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(0);
    }

    [Test]
    public async Task Appended_events_round_trip() {
        using var tmp = TempDir.WithPathTo("telemetry-spool.jsonl", out var spoolPath);
        var spool = new TelemetrySpool(spoolPath);
        spool.Append([Event("a"), Event("b")], 0);

        var drained = spool.DrainAll(0);

        await Assert.That(drained.Count).IsEqualTo(2);
        await Assert.That(drained[0].Name).IsEqualTo("a");
        await Assert.That(drained[1].Name).IsEqualTo("b");
        await Assert.That(drained[0].Properties["source"]!.GetValue<string>()).IsEqualTo("cli");
    }

    [Test]
    public async Task Appends_accumulate_across_instances() {
        using var tmp = TempDir.WithPathTo("telemetry-spool.jsonl", out var path);
        new TelemetrySpool(path).Append([Event("a")], 0);
        new TelemetrySpool(path).Append([Event("b")], 0);

        await Assert.That(new TelemetrySpool(path).DrainAll(0).Count).IsEqualTo(2);
    }

    [Test]
    public async Task Clear_empties_the_spool() {
        using var tmp = TempDir.WithPathTo("telemetry-spool.jsonl", out var path);
        var spool = new TelemetrySpool(path);
        spool.Append([Event("a")], 0);
        spool.Clear();

        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(0);
    }

    [Test]
    public async Task Corrupt_lines_are_skipped_not_fatal() {
        using var tmp = TempDir.WithPathTo("telemetry-spool.jsonl", out var path);
        File.WriteAllText(path, "{ not json\n");
        var spool = new TelemetrySpool(path);
        spool.Append([Event("good")], 0);

        var drained = spool.DrainAll(0);

        await Assert.That(drained.Count).IsEqualTo(1);
        await Assert.That(drained[0].Name).IsEqualTo("good");
    }

    [Test]
    public async Task Type_mismatched_fields_are_skipped_not_fatal() {
        using var tmp = TempDir.WithPathTo("telemetry-spool.jsonl", out var path);
        // Structurally valid JSON with a wrong field type: GetValue<string>() throws
        // InvalidOperationException, not JsonException, so a narrow filter lets it escape.
        File.WriteAllText(path, "{\"event\":123,\"timestamp\":\"1970-01-01T00:00:00+00:00\",\"properties\":{},\"opt_outs\":0}\n");
        var spool = new TelemetrySpool(path);
        spool.Append([Event("good")], 0);

        var drained = spool.DrainAll(0);

        await Assert.That(drained.Count).IsEqualTo(1);
        await Assert.That(drained[0].Name).IsEqualTo("good");
    }

    // Drop-oldest keeps the newest events, which are the ones most likely to still matter.
    [Test]
    public async Task Oldest_events_are_dropped_past_the_cap() {
        using var tmp = TempDir.WithPathTo("telemetry-spool.jsonl", out var path);
        var spool = new TelemetrySpool(path, maxEvents: 10);

        for (var i = 0; i < 25; i++) spool.Append([Event($"e{i}")], 0);

        var drained = spool.DrainAll(0);

        await Assert.That(drained.Count).IsEqualTo(10);
        await Assert.That(drained[0].Name).IsEqualTo("e15");
        await Assert.That(drained[^1].Name).IsEqualTo("e24");
    }

    [Test]
    public async Task Unusable_path_degrades_rather_than_throwing_on_append() {
        // Enumerated filters have missed exception categories twice in this namespace; the
        // never-throw constraint is absolute. Path.GetDirectoryName on a path with embedded
        // NUL returns "", and Directory.CreateDirectory("") throws ArgumentException, which
        // escaped the old enumerated filter. The widened catch in Append swallows it.
        var spool = new TelemetrySpool("bad\0path.jsonl");

        // Append must degrade, not throw — this exercises the widened catch
        spool.Append([Event("a")], 0);

        // DrainAll and Clear don't actually exercise their catches on this path
        // (File.Exists swallows the ArgumentException internally and returns false),
        // but calling them proves they don't throw on a junk path.
        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(0);
        spool.Clear();
    }

    // The join key is a per-auth-run correlation id held in memory for that run only. Every other
    // exit that could write it out is already covered — the debug renderer prints a placeholder —
    // but the spool writes properties verbatim, so an undeliverable event would park the key in a
    // file under the user's config directory. Delivery fails on a blocked, offline or slow network,
    // which is exactly when nobody is watching.
    [Test]
    public async Task The_join_key_is_stripped_before_an_event_is_parked_on_disk() {
        using var tmp = TempDir.WithPathTo("telemetry-spool.jsonl", out var path);
        var spool = new TelemetrySpool(path);
        const string key = "0123456789abcdef0123456789abcdef";

        spool.Append([new TelemetryEvent(
            "cli_setup_started",
            new JsonObject { ["source"] = "cli", [SetupJoin.PropertyName] = key },
            DateTimeOffset.UnixEpoch)], 0);

        await Assert.That(await File.ReadAllTextAsync(path)).DoesNotContain(key);
    }

    // Stripping one property must not cost the rest of the event: a parked report is still replayed
    // in full, minus the key.
    [Test]
    public async Task Stripping_the_key_leaves_every_other_property_intact() {
        using var tmp = TempDir.WithPathTo("telemetry-spool.jsonl", out var path);
        var spool = new TelemetrySpool(path);

        spool.Append([new TelemetryEvent(
            "cli_setup_started",
            new JsonObject {
                ["source"]               = "cli",
                ["has_existing_profile"] = true,
                [SetupJoin.PropertyName] = "0123456789abcdef0123456789abcdef",
            },
            DateTimeOffset.UnixEpoch)], 0);

        var replayed = spool.DrainAll(0);

        await Assert.That(replayed.Count).IsEqualTo(1);
        await Assert.That(replayed[0].Name).IsEqualTo("cli_setup_started");
        await Assert.That(replayed[0].Properties["source"]!.GetValue<string>()).IsEqualTo("cli");
        await Assert.That(replayed[0].Properties["has_existing_profile"]!.GetValue<bool>()).IsTrue();
        await Assert.That(replayed[0].Properties[SetupJoin.PropertyName]).IsNull();
    }

    // The caller's own event object is shared with the in-memory queue, so stripping must work on a
    // copy — mutating it here would silently drop the key from an event still awaiting delivery.
    [Test]
    public async Task Stripping_does_not_mutate_the_caller_s_event() {
        using var tmp = TempDir.WithPathTo("telemetry-spool.jsonl", out var path);
        var spool = new TelemetrySpool(path);
        var props = new JsonObject { [SetupJoin.PropertyName] = "0123456789abcdef0123456789abcdef" };
        var e     = new TelemetryEvent("cli_setup_started", props, DateTimeOffset.UnixEpoch);

        spool.Append([e], 0);

        await Assert.That(props[SetupJoin.PropertyName]).IsNotNull();
    }
}
