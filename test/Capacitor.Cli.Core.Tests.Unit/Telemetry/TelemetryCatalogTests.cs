using System.Text.RegularExpressions;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

public partial class TelemetryCatalogTests {
    static IEnumerable<PropertySpec> AllProperties =>
        TelemetryCatalog.Current.Shared.Concat(TelemetryCatalog.Current.Events.SelectMany(e => e.Properties));

    [Test]
    public async Task Every_event_name_is_unique_snake_case_past_tense_object_action() {
        var names = TelemetryCatalog.Current.Events.Select(e => e.Name).ToList();

        await Assert.That(names).IsNotEmpty();
        await Assert.That(names.Where(n => !SnakeCase().IsMatch(n))).IsEmpty();
        await Assert.That(names.Distinct().Count()).IsEqualTo(names.Count);
    }

    [Test]
    public async Task Every_string_property_is_an_enum_or_a_fixed_shape_id() {
        var properties = AllProperties.ToList();

        await Assert.That(properties.Where(p => !Enum.IsDefined(p.Kind))).IsEmpty();
        await Assert.That(properties.Where(p => p.Kind == PropertyKind.Id && string.IsNullOrEmpty(p.Pattern)).Select(p => p.Name)).IsEmpty();
        await Assert.That(properties.Where(p => p.Kind == PropertyKind.Enum && (p.Values is null || p.Values.Count == 0)).Select(p => p.Name)).IsEmpty();
        await Assert.That(properties.Where(p => p.Kind == PropertyKind.Enum && !ClosedWithoutOther(p) && !p.Values!.Contains("other")).Select(p => p.Name)).IsEmpty();
        await Assert.That(properties.Where(p => p.Kind == PropertyKind.Int && p.Max <= p.Min).Select(p => p.Name)).IsEmpty();
    }

    /// <summary>The guard keeps a shared property only when the catalog declares it.</summary>
    [Test]
    public async Task Every_shared_property_the_cli_stamps_is_declared() {
        string[] stamped = [
            "source", "app_version", "build_channel", "os", "os_major", "arch", "edition", "logged_in", "is_ci", "is_headless",
            "org", "join_id", "site_variant", "web_device_id_capacitor", "web_device_id_www",
        ];

        await Assert.That(stamped.Except(TelemetryCatalog.Current.Shared.Select(p => p.Name))).IsEmpty();
    }

    [Test]
    [Arguments(0, "lt_1s")]
    [Arguments(999, "lt_1s")]
    [Arguments(1_000, "1_5s")]
    [Arguments(4_999, "1_5s")]
    [Arguments(5_000, "5_30s")]
    [Arguments(30_000, "30s_2m")]
    [Arguments(120_000, "2_10m")]
    [Arguments(600_000, "gt_10m")]
    [Arguments(-5, "lt_1s")]
    public async Task A_duration_falls_into_its_bucket(int ms, string wire) =>
        await Assert.That(DurationBuckets.From(TimeSpan.FromMilliseconds(ms)).Wire()).IsEqualTo(wire);

    [Test]
    [Arguments(null, "none")]
    [Arguments("http://localhost:51234", "local")]
    [Arguments("http://localhost:6000", "self_hosted")]
    [Arguments("https://acme.kcap.ai", "cloud")]
    [Arguments("https://kcap.corp.example", "self_hosted")]
    public async Task A_run_reports_the_edition_its_server_belongs_to(string? serverUrl, string wire) {
        var local = new LocalEndpoints(new StateRead<InstallRegistry>.Present(new InstallRegistry(
            new LocalInstallation("inst-1", 51234, "http://localhost:51234", "1.0.0"), [])));

        await Assert.That(TelemetryEditions.For(serverUrl, local).Wire()).IsEqualTo(wire);
    }

    static bool ClosedWithoutOther(PropertySpec p) => p.Name is "result" or "duration_bucket" or "p50_bucket";

    [GeneratedRegex("^[a-z]+(_[a-z0-9]+)+$")]
    private static partial Regex SnakeCase();
}
