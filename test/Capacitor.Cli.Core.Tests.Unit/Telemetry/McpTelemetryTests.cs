using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Telemetry.Catalog;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

public class McpTelemetryTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    static readonly DateOnly Day = new(2026, 11, 30);

    static readonly HashSet<string> Declared = ["search_memories", "get_turn"];

    readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 30, 15, 0, 0, TimeSpan.Zero));

    const string SelfHostedEndpoint = "https://ph.example";

    TelemetryProbe StartCapturing() => TelemetryProbe.Live("mcp-server", Config.Root, time: _time);

    TelemetryProbe Live(string endpoint, string serverUrl, TelemetryEdition edition) {
        var probe = TelemetryProbe.Start(
            new TelemetryStartup("mcp-server", serverUrl, AuthEndpoints.DefaultSignupUrl, false, false) { Endpoint = endpoint, Edition = edition },
            Config.Root, time: _time);
        TelemetryTestGuards.AssertEnabled("mcp-server", Config.Root, probe.Telemetry);
        return probe;
    }

    IReadOnlyList<McpToolsDailyEvent> TakeDue(DateOnly today) =>
        [.. McpUsageLedger.TakeDue(Config.Root, HostsSettings.DefaultTelemetry, new DateTimeOffset(today.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) + McpUsageLedger.Grace)
            .Select(r => r.Event)];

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
        await Assert.That(TakeDue(Day.AddDays(1)))
            .IsEquivalentTo([new McpToolsDailyEvent(Day, "kcap-memory", "get_turn", 1, 0, DurationBucket.OneToFiveSeconds)]);
    }

    /// <summary>A process that holds several servers' tools reports each call as its own server would.</summary>
    [Test]
    public async Task Each_call_is_counted_under_the_server_that_has_the_tool() {
        var probe = StartCapturing();
        var tools = new Dictionary<string, IReadOnlySet<string>> {
            ["kcap-memory"]   = new HashSet<string> { "search_memories" },
            ["kcap-sessions"] = new HashSet<string> { "get_turn" },
        };

        await using (var mcp = new McpTelemetry(probe.Telemetry, Config.Root, tools, _time)) {
            mcp.ToolCalled("get_turn", ok: true, TimeSpan.Zero);
            mcp.ToolCalled("search_memories", ok: false, TimeSpan.Zero);
            mcp.ToolCalled("no_such_tool", ok: false, TimeSpan.Zero);
        }

        await Assert.That(TakeDue(Day.AddDays(1))).IsEquivalentTo([
            new McpToolsDailyEvent(Day, "kcap-sessions", "get_turn", 1, 0, DurationBucket.UnderOneSecond),
            new McpToolsDailyEvent(Day, "kcap-memory", "search_memories", 1, 1, DurationBucket.UnderOneSecond),
            new McpToolsDailyEvent(Day, "other", "other", 1, 1, DurationBucket.UnderOneSecond),
        ]);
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
        await Assert.That(TakeDue(Day.AddDays(2)).Select(e => e.Day)).IsEquivalentTo([Day]);
    }

    /// <summary>A server whose run still waits on a usage-data choice may be told no, so it puts nothing on disk and
    /// takes nothing off it.</summary>
    [Test]
    public async Task A_server_awaiting_a_usage_data_choice_records_saves_and_takes_nothing() {
        RecordYesterday();
        var probe = TelemetryProbe.Start(
            new TelemetryStartup("mcp-server", null, AuthEndpoints.DefaultSignupUrl, false, false, Unsaved: UnsavedConsent.Pending),
            Config.Root, time: _time);
        await Assert.That(probe.Telemetry.AwaitingChoice).IsTrue();

        await using (var mcp = Mcp(probe)) {
            mcp.ToolCalled("get_turn", ok: true, TimeSpan.Zero);
            _time.Advance(McpTelemetry.SaveEvery);
        }

        await Assert.That(probe.Captured("mcp_tools_daily")).IsEmpty();
        await Assert.That(TakeDue(Day.AddDays(3)).Select(e => (e.Day, e.Tool))).IsEquivalentTo([(Day, "search_memories")]);
    }

    [Test]
    public async Task A_device_that_opted_out_records_saves_and_sends_nothing() {
        TelemetryState.SetEnabled(false, Config.Root);
        var probe = TelemetryProbe.Start("mcp-server", Config.Root, time: _time);

        await using (var mcp = Mcp(probe)) {
            mcp.ToolCalled("get_turn", ok: true, TimeSpan.Zero);
            _time.Advance(McpTelemetry.SaveEvery);
        }
        _time.Advance(TimeSpan.FromDays(1));

        await Assert.That(McpTelemetry.SendDue(probe.Telemetry, Config.Root, _time)).IsEqualTo(0);
        await Assert.That(probe.Events).IsEmpty();
        await Assert.That(Directory.Exists(Config.PathTo(McpUsageLedger.DirectoryName))).IsFalse();
    }

    /// <summary>Tool use goes to the telemetry host it was recorded for, under the org and edition it was recorded
    /// under, whichever profile the run that sends it uses.</summary>
    [Test]
    public async Task Tool_use_is_sent_to_its_own_host_under_its_own_org() {
        var recording = Live(SelfHostedEndpoint, "https://acme.kcap.ai", TelemetryEdition.Cloud);
        await using (var mcp = Mcp(recording)) {
            mcp.ToolCalled("get_turn", ok: true, TimeSpan.Zero);
        }
        _time.Advance(TimeSpan.FromDays(1));

        var otherHost = Live(HostsSettings.DefaultTelemetry, "https://globex.kcap.ai", TelemetryEdition.Cloud);
        await Assert.That(McpTelemetry.SendDue(otherHost.Telemetry, Config.Root, _time)).IsEqualTo(0);

        var sameHost = Live(SelfHostedEndpoint, "https://globex.kcap.ai", TelemetryEdition.SelfHosted);
        await Assert.That(McpTelemetry.SendDue(sameHost.Telemetry, Config.Root, _time)).IsEqualTo(1);
        var sent = sameHost.Only("mcp_tools_daily").Properties;
        await Assert.That(sent["org"]!.GetValue<string>()).IsEqualTo("acme");
        await Assert.That(sent["edition"]!.GetValue<string>()).IsEqualTo("cloud");
    }

    /// <summary>Two orgs' use of one day is two rollups, each carrying its own org; use recorded with no org carries
    /// none, not the sending run's.</summary>
    [Test]
    public async Task Each_org_s_rollup_carries_its_own_org() {
        foreach (var server in new[] { "https://acme.kcap.ai", "https://globex.kcap.ai", "https://kcap.example.com" }) {
            var recording = Live(HostsSettings.DefaultTelemetry, server, ServerEditions.For(server, LocalEndpoints.None));
            await using var mcp = Mcp(recording);
            mcp.ToolCalled("get_turn", ok: true, TimeSpan.Zero);
        }
        _time.Advance(TimeSpan.FromDays(1));

        var sending = Live(HostsSettings.DefaultTelemetry, "https://initech.kcap.ai", TelemetryEdition.Cloud);
        McpTelemetry.SendDue(sending.Telemetry, Config.Root, _time);

        await Assert.That(sending.Captured("mcp_tools_daily").Select(e => $"{e.Properties["org"]}/{e.Properties["edition"]}"))
            .IsEquivalentTo(["acme/cloud", "globex/cloud", "/self_hosted"]);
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
