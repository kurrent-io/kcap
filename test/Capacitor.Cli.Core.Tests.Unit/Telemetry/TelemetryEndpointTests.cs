using System.Globalization;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

/// <summary>
/// A profile's <c>hosts.telemetry</c> decides where a run's events go, and each endpoint keeps its own
/// spool: events parked under one profile's host must never be replayed to another's.
/// </summary>
public class TelemetryEndpointTests : IDisposable {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    readonly WireMockServer _host = WireMockServer.Start();

    public void Dispose() => _host.Stop();

    static TelemetryEvent Event(string name, DateTimeOffset? at = null) =>
        new(name, new JsonObject { ["source"] = "cli" }, at ?? DateTimeOffset.UtcNow);

    static TelemetryStartup Startup(string endpoint) =>
        new("status", null, "https://signup.example", Suppressed: false, Debug: false) { Endpoint = endpoint };

    [Test]
    public async Task Events_go_to_the_runs_endpoint_and_not_another_endpoints_spool() {
        _host.Given(Request.Create().WithPath("/batch/").UsingPost()).RespondWith(Response.Create().WithStatusCode(200));
        var parked = DateTimeOffset.UnixEpoch.AddMinutes(1);
        var sent   = DateTimeOffset.UnixEpoch.AddMinutes(2);
        TelemetrySpool.For(Config.Root).Append([Event("first_run", parked)], 0);

        var sink = CliTelemetry.LiveSink(Startup(_host.Urls[0]), Config.Root, TimeProvider.System, default, optOuts: 0);
        sink.Enqueue(Event("first_run", sent));

        await Assert.That(await sink.FlushAsync("device-1", TimeSpan.FromSeconds(5))).IsTrue();

        var body = _host.LogEntries.Single().RequestMessage.Body!;
        var timestamps = JsonNode.Parse(body)!["batch"]!.AsArray()
            .Select(e => DateTimeOffset.Parse(e!["timestamp"]!.GetValue<string>(), CultureInfo.InvariantCulture));
        await Assert.That(timestamps).IsEquivalentTo([sent]);
        await Assert.That(TelemetrySpool.For(Config.Root).DrainAll(0).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Desktop_sends_to_the_profiles_telemetry_host() {
        _host.Given(Request.Create().WithPath("/batch/").UsingPost()).RespondWith(Response.Create().WithStatusCode(200));
        var startup = TelemetryStartup.ForDesktopApp(
            "https://kcap.example", "https://signup.example", UnsavedConsent.Share, _host.Urls[0], TelemetryEdition.SelfHosted);
        TelemetrySpool.For(Config.Root).Append([Event("parked")], 0);

        var sink = CliTelemetry.LiveSink(startup, Config.Root, TimeProvider.System, default, optOuts: 0);
        sink.Enqueue(Event("first_run"));

        await Assert.That(await sink.FlushAsync("device-1", TimeSpan.FromSeconds(5))).IsTrue();

        await Assert.That(_host.LogEntries.Count).IsEqualTo(1);
        await Assert.That(TelemetrySpool.For(Config.Root).DrainAll(0).Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("https://phog.kurrent.io", "https://phog.kurrent.io/", true)]
    [Arguments("https://phog.kurrent.io", "https://PHOG.kurrent.io", true)]
    [Arguments("https://ph.example", "https://phog.kurrent.io", false)]
    [Arguments("https://ph.example", "https://other.example", false)]
    public async Task One_spool_per_endpoint(string first, string second, bool shared) {
        TelemetrySpool.For(Config.Root, first).Append([Event("parked")], 0);

        await Assert.That(TelemetrySpool.For(Config.Root, second).DrainAll(0).Count).IsEqualTo(shared ? 1 : 0);
    }

    [Test]
    public async Task Opting_out_clears_every_endpoints_spool() {
        TelemetrySpool.For(Config.Root).Append([Event("a")], 0);
        TelemetrySpool.For(Config.Root, "https://ph.example").Append([Event("b")], 0);
        TelemetrySpool.For(Config.Root, "https://ph.example").MarkUnreachable(DateTimeOffset.UtcNow);

        TelemetryState.SetEnabled(false, Config.Root);

        await Assert.That(TelemetrySpool.For(Config.Root).DrainAll(0).Count).IsEqualTo(0);
        await Assert.That(TelemetrySpool.For(Config.Root, "https://ph.example").DrainAll(0).Count).IsEqualTo(0);
        await Assert.That(TelemetrySpool.For(Config.Root, "https://ph.example").UnreachableSince() is null).IsTrue();
    }
}
