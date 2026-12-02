using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

public class McpTelemetryTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    static readonly DateOnly Day = new(2026, 11, 30);

    static readonly HashSet<string> Declared = ["search_memories", "get_turn"];

    readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 30, 15, 0, 0, TimeSpan.Zero));

    TelemetryProbe StartCapturing() => TelemetryProbe.Live("mcp-server", Config.Root, time: _time);

    McpTelemetry Mcp(TelemetryProbe probe, string server = "kcap-memory") =>
        new(probe.Telemetry, Config.Root, server, Declared, _time);

    void RecordYesterday() {
        var ledger = new McpUsageLedger(Config.Root, "kcap-memory", Declared, _time);
        ledger.Record("search_memories", ok: false, TimeSpan.FromMilliseconds(120));
        ledger.Save();
        _time.Advance(TimeSpan.FromDays(1));
    }

    [Test]
    public async Task A_server_start_sends_the_past_days_rollups_stamped_at_their_days_end() {
        RecordYesterday();
        var probe = StartCapturing();

        await using (Mcp(probe)) { }

        var e = probe.Only("mcp_tools_daily");
        await Assert.That(e.Timestamp).IsEqualTo(new DateTimeOffset(2026, 11, 30, 23, 59, 59, TimeSpan.Zero));
        await Assert.That(e.Properties["server"]!.GetValue<string>()).IsEqualTo("kcap-memory");
        await Assert.That(e.Properties["tool"]!.GetValue<string>()).IsEqualTo("search_memories");
        await Assert.That(e.Properties["calls"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(e.Properties["errors"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(e.Properties["p50_bucket"]!.GetValue<string>()).IsEqualTo("lt_1s");
        await Assert.That(probe.Sink.Flushes).IsGreaterThanOrEqualTo(1);
    }

    /// <summary>Tool arguments can carry repo paths, prompts and session ids. An allowlist, so data leaked under
    /// any other key still fails.</summary>
    [Test]
    public async Task No_argument_data_is_carried() {
        RecordYesterday();
        var probe = StartCapturing();

        await using (Mcp(probe)) { }

        HashSet<string> allowed = [
            "server", "tool", "calls", "errors", "p50_bucket",
            "source", "app_version", "build_channel", "os", "os_major", "arch", "edition", "is_ci", "is_headless", "logged_in",
        ];
        await Assert.That(probe.Only("mcp_tools_daily").Properties.Select(p => p.Key).Where(k => !allowed.Contains(k))).IsEmpty();
    }

    /// <summary>Calls reach disk when the session ends, for the next run to send once their day is over.</summary>
    [Test]
    public async Task Ending_a_session_saves_its_calls_for_a_later_run() {
        var probe = StartCapturing();

        await using (var mcp = Mcp(probe)) {
            mcp.ToolCalled("get_turn", ok: true, TimeSpan.FromSeconds(2));
        }

        await Assert.That(probe.Captured("mcp_tools_daily")).IsEmpty();
        await Assert.That(McpUsageLedger.TakeDue(Config.Root, Day.AddDays(1)))
            .IsEquivalentTo([new McpToolsDailyEvent(Day, "kcap-memory", "get_turn", 1, 0, DurationBucket.OneToFiveSeconds)]);
    }

    /// <summary>A killed server runs no exit handler, so pending calls reach disk every few minutes.</summary>
    [Test]
    public async Task Pending_calls_are_saved_periodically() {
        var probe = StartCapturing();
        await using var mcp = Mcp(probe);
        mcp.ToolCalled("get_turn", ok: true, TimeSpan.Zero);

        _time.Advance(McpTelemetry.SaveEvery);

        await Assert.That(Directory.EnumerateFiles(Config.PathTo(McpUsageLedger.DirectoryName), "*.json", SearchOption.AllDirectories)).Count().IsEqualTo(1);
    }

    /// <summary>A long-lived command such as the daemon would otherwise hold the taken rollups, already deleted from
    /// disk, until it exits.</summary>
    [Test]
    public async Task Sending_due_rollups_flushes_them_at_once() {
        RecordYesterday();
        var probe = TelemetryProbe.Live("daemon", Config.Root, time: _time);

        await Assert.That(McpTelemetry.SendDue(probe.Telemetry, Config.Root, _time)).IsEqualTo(1);

        await Assert.That(probe.Sink.Flushes).IsEqualTo(1);
    }

    [Test]
    public async Task A_facade_that_is_off_records_and_sends_nothing() {
        RecordYesterday();
        var probe = TelemetryProbe.Start("mcp-server", Config.Root, suppressed: true, time: _time);

        await using (var mcp = Mcp(probe)) {
            mcp.ToolCalled("get_turn", ok: true, TimeSpan.Zero);
        }

        await Assert.That(probe.Events).IsEmpty();
        await Assert.That(McpUsageLedger.TakeDue(Config.Root, Day.AddDays(2)).Select(e => e.Day)).IsEquivalentTo([Day]);
    }

    [Test]
    public async Task SafeToolName_returns_unknown_when_params_is_missing() {
        var request = new JsonObject();

        await Assert.That(McpTelemetry.SafeToolName(request)).IsEqualTo("unknown");
    }

    [Test]
    public async Task SafeToolName_returns_unknown_when_params_is_not_an_object() {
        var request = new JsonObject { ["params"] = "not-an-object" };

        await Assert.That(McpTelemetry.SafeToolName(request)).IsEqualTo("unknown");
    }

    [Test]
    public async Task SafeToolName_returns_unknown_when_name_is_missing() {
        var request = new JsonObject { ["params"] = new JsonObject() };

        await Assert.That(McpTelemetry.SafeToolName(request)).IsEqualTo("unknown");
    }

    [Test]
    public async Task SafeToolName_returns_unknown_when_name_is_not_a_string() {
        var request = new JsonObject { ["params"] = new JsonObject { ["name"] = 123 } };

        await Assert.That(McpTelemetry.SafeToolName(request)).IsEqualTo("unknown");
    }

    // ── ResponseOk: every kcap MCP server's tools/call dispatch catches its own exceptions and
    // returns isError:true rather than throwing, so "dispatch returned a string" says nothing
    // about success — this is what the wrapper reads instead. ───────────────────────────────────

    [Test]
    public async Task ResponseOk_is_false_when_the_result_carries_isError_true() {
        const string response = """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"boom"}],"isError":true}}""";

        await Assert.That(McpTelemetry.ResponseOk(response)).IsFalse();
    }

    [Test]
    public async Task ResponseOk_is_true_when_isError_is_absent() {
        // The real wire shape on success: BuildToolResult's `isError ? true : null` combined with
        // DefaultIgnoreCondition.WhenWritingNull means a successful call omits the key entirely.
        const string response = """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"ok"}]}}""";

        await Assert.That(McpTelemetry.ResponseOk(response)).IsTrue();
    }

    [Test]
    public async Task ResponseOk_is_true_when_isError_is_explicitly_false() {
        const string response = """{"jsonrpc":"2.0","id":1,"result":{"content":[],"isError":false}}""";

        await Assert.That(McpTelemetry.ResponseOk(response)).IsTrue();
    }

    [Test]
    public async Task ResponseOk_never_throws_on_malformed_json() {
        await Assert.That(McpTelemetry.ResponseOk("not json at all")).IsTrue();
        await Assert.That(McpTelemetry.ResponseOk("")).IsTrue();
        await Assert.That(McpTelemetry.ResponseOk("""{"result":"not-an-object"}""")).IsTrue();
        await Assert.That(McpTelemetry.ResponseOk("""{"result":{"isError":"not-a-bool"}}""")).IsTrue();
    }

    [Test]
    public async Task ResponseOk_is_true_for_a_jsonrpc_error_envelope() {
        // A protocol-level error (bad method, malformed request) is a different failure shape
        // entirely — {"error":...}, no "result" at all — distinct from the tool-level
        // isError:true this helper exists to read. Not this helper's concern either way: it
        // returns true (no isError:true found), same as any other shape lacking that flag.
        const string response = """{"jsonrpc":"2.0","id":1,"error":{"code":-32601,"message":"Method not found"}}""";

        await Assert.That(McpTelemetry.ResponseOk(response)).IsTrue();
    }
}
