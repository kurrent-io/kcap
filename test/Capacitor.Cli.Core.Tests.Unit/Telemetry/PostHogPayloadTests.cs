using System.Globalization;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

public class PostHogPayloadTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    const string Declared = "thing_happened";

    static readonly TelemetryCatalog Catalog = new(
        [
            new PropertySpec("source", PropertyKind.Enum, ["cli", "desktop", "other"]),
            new PropertySpec("org", PropertyKind.Id, Pattern: "^[a-z0-9][a-z0-9-]{0,62}$"),
        ],
        [
            new EventSpec(Declared, "", "", "", "", [
                new PropertySpec("tool", PropertyKind.Enum, ["a", "other"]),
                new PropertySpec("agents_configured", PropertyKind.Int, Min: 0, Max: 12),
                new PropertySpec("ok", PropertyKind.Bool),
            ], "", ""),
        ]);

    static TelemetryEvent Event(string name = Declared, JsonObject? properties = null) =>
        new(name, properties ?? new JsonObject { ["source"] = "cli" }, DateTimeOffset.UnixEpoch);

    static JsonArray Batch(params TelemetryEvent[] events) =>
        JsonNode.Parse(PostHogPayload.Build(events, "phc_test", "device-1", Catalog)!)!["batch"]!.AsArray();

    static JsonObject Properties(params TelemetryEvent[] events) => Batch(events)[0]!["properties"]!.AsObject();

    [Test]
    public async Task Batch_carries_token_and_events() {
        var root = JsonNode.Parse(PostHogPayload.Build([Event()], "phc_test", "device-1", Catalog)!)!.AsObject();

        await Assert.That(root["api_key"]!.GetValue<string>()).IsEqualTo("phc_test");
        await Assert.That(root["batch"]!.AsArray().Count).IsEqualTo(1);
        await Assert.That(root["batch"]![0]!["event"]!.GetValue<string>()).IsEqualTo(Declared);
    }

    [Test]
    public async Task Every_event_is_personless_and_geoip_free() {
        var props = Properties(Event());

        await Assert.That(props["distinct_id"]!.GetValue<string>()).IsEqualTo("device-1");
        await Assert.That(props["$process_person_profile"]!.GetValue<bool>()).IsFalse();
        await Assert.That(props.ContainsKey("$ip")).IsTrue();
        await Assert.That(props["$ip"]).IsNull();
        // $ip: null alone falls back to the connecting IP for GeoIP; $geoip_disable is the switch for the enrichment.
        await Assert.That(props["$geoip_disable"]!.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task Declared_values_in_range_survive() {
        var props = Properties(Event(properties: new JsonObject {
            ["source"] = "cli", ["tool"] = "a", ["agents_configured"] = 3, ["ok"] = true,
        }));

        await Assert.That(props["source"]!.GetValue<string>()).IsEqualTo("cli");
        await Assert.That(props["tool"]!.GetValue<string>()).IsEqualTo("a");
        await Assert.That(props["agents_configured"]!.GetValue<long>()).IsEqualTo(3L);
        await Assert.That(props["ok"]!.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task Payload_drops_undeclared_and_out_of_range_values() {
        var props = Properties(Event(properties: new JsonObject {
            ["tool"]              = "/Users/jane/secret",
            ["flags"]             = new JsonArray(JsonValue.Create("--x")),
            ["agents_configured"] = 99,
            ["unknown_prop"]      = "x",
            ["ok"]                = new JsonObject { ["nested"] = true },
        }));

        await Assert.That(props["tool"]!.GetValue<string>()).IsEqualTo("other");
        await Assert.That(props.ContainsKey("flags")).IsFalse();
        await Assert.That(props.ContainsKey("agents_configured")).IsFalse();
        await Assert.That(props.ContainsKey("unknown_prop")).IsFalse();
        await Assert.That(props.ContainsKey("ok")).IsFalse();
    }

    [Test]
    public async Task Payload_drops_events_not_in_the_catalog() {
        var batch = Batch(Event("cli_setup_tenant_none"), Event());

        await Assert.That(batch.Select(e => e!["event"]!.GetValue<string>())).IsEquivalentTo([Declared]);
        await Assert.That(PostHogPayload.Build([Event("cli_setup_tenant_none")], "phc_test", "device-1", Catalog)).IsNull();
    }

    [Test]
    public async Task An_org_that_is_not_a_slug_is_dropped_with_its_group() {
        var props = Properties(Event(properties: new JsonObject {
            ["org"]     = "/Users/jane",
            ["$groups"] = new JsonObject { ["organization"] = "/Users/jane" },
        }));

        await Assert.That(props.ContainsKey("org")).IsFalse();
        await Assert.That(props.ContainsKey("$groups")).IsFalse();
    }

    /// <summary>The org travels inside the parked event, so a later flush by a run on another profile cannot change it.</summary>
    [Test]
    public async Task A_spooled_event_keeps_the_org_it_was_captured_under() {
        var probe = TelemetryProbe.Live("status", Config.Root, serverUrl: "https://acme.kcap.ai");
        probe.Telemetry.Capture(new FirstRunEvent());

        var spool = TelemetrySpool.For(Config.Root);
        spool.Append(probe.Events, 0);
        var props = JsonNode.Parse(PostHogPayload.Build(spool.DrainAll(0), "phc_test", "device-1", TelemetryCatalog.Current)!)!
            ["batch"]![0]!["properties"]!.AsObject();

        await Assert.That(props["org"]!.GetValue<string>()).IsEqualTo("acme");
        await Assert.That(props["$groups"]!["organization"]!.GetValue<string>()).IsEqualTo("acme");
    }

    [Test]
    public async Task Timestamp_is_round_trip_iso8601() {
        var ts = Batch(Event())[0]!["timestamp"]!.GetValue<string>();

        await Assert.That(DateTimeOffset.Parse(ts, CultureInfo.InvariantCulture)).IsEqualTo(DateTimeOffset.UnixEpoch);
    }

    // The org group is only sound where the Helm chart guarantees Tenant__Name == slug.
    [Test]
    [Arguments("https://acme.kcap.ai", "acme")]
    [Arguments("https://acme.kcap.ai/", "acme")]
    [Arguments("https://ACME.kcap.ai", "acme")]
    public async Task Saas_urls_yield_the_slug(string url, string expected) {
        await Assert.That(PostHogPayload.OrgGroup(url)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("https://capacitor.internal.corp")]
    [Arguments("http://localhost:5000")]
    [Arguments("https://kcap.ai")]
    [Arguments("not a url")]
    [Arguments(null)]
    public async Task Non_saas_urls_yield_no_group(string? url) {
        await Assert.That(PostHogPayload.OrgGroup(url)).IsNull();
    }

    /// <summary>A spooled event is rebuilt on every retry, so Build writing into it would compound across attempts.</summary>
    [Test]
    public async Task Build_does_not_mutate_the_source_event() {
        var e = Event(properties: new JsonObject { ["source"] = "cli", ["tool"] = "/Users/jane" });

        Batch(e);

        await Assert.That(e.Properties.Select(p => p.Key)).IsEquivalentTo(["source", "tool"]);
        await Assert.That(e.Properties["tool"]!.GetValue<string>()).IsEqualTo("/Users/jane");
    }

    /// <summary>The picker's choice and the server's edition are separate properties, and both reach the payload.</summary>
    [Test]
    public async Task The_chosen_edition_travels_beside_the_servers_edition() {
        var chosen = new TelemetryEvent("setup_edition_chosen",
            new JsonObject { ["edition_choice"] = "local", ["edition"] = "cloud" }, DateTimeOffset.UnixEpoch);

        var sent = JsonNode.Parse(PostHogPayload.Build([chosen], "phc_test", "device-1", TelemetryCatalog.Current)!)!["batch"]![0]!["properties"]!;

        await Assert.That(sent["edition_choice"]!.GetValue<string>()).IsEqualTo("local");
        await Assert.That(sent["edition"]!.GetValue<string>()).IsEqualTo("cloud");
    }
}
