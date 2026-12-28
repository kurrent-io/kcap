using Capacitor.Cli.Core.Telemetry;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

/// <summary>
/// Tests for <see cref="TelemetryDeviceId"/>, the anonymous device id in its own lock-free file. The
/// <see cref="TelemetryState.SetEnabled"/> cases share one root with <c>telemetry.json</c>, as production does.
/// </summary>
public class TelemetryDeviceIdTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    [Test]
    public async Task Read_of_missing_file_is_null() {
        await Assert.That(TelemetryDeviceId.ReadPersisted(Config.Root)).IsNull();
    }

    [Test]
    public async Task Device_id_is_created_once_and_is_stable() {
        var first  = TelemetryDeviceId.GetOrCreate(Config.Root);
        var second = TelemetryDeviceId.GetOrCreate(Config.Root);

        await Assert.That(first).IsNotNull();
        await Assert.That(second).IsEqualTo(first);
        await Assert.That(TelemetryDeviceId.ReadPersisted(Config.Root)).IsEqualTo(first);
    }

    [Test]
    public async Task Device_id_is_a_bare_guid_with_no_hyphens() {
        var id = TelemetryDeviceId.GetOrCreate(Config.Root)!;

        await Assert.That(id.Length).IsEqualTo(32);
        await Assert.That(id.Contains('-')).IsFalse();
    }

    [Test]
    public async Task Second_get_or_create_does_not_rewrite_file_when_id_exists() {
        var path = Config.PathTo("telemetry-device.json");

        // First call creates the ID and writes the file.
        TelemetryDeviceId.GetOrCreate(Config.Root);
        await Task.Delay(10);   // ensure timestamp granularity

        var timestampAfterFirstCall = File.GetLastWriteTimeUtc(path);
        await Task.Delay(10);   // ensure time passes before second call

        // Second call should return the same ID without rewriting.
        TelemetryDeviceId.GetOrCreate(Config.Root);

        var timestampAfterSecondCall = File.GetLastWriteTimeUtc(path);

        await Assert.That(timestampAfterSecondCall).IsEqualTo(timestampAfterFirstCall);
    }

    [Test]
    public async Task Corrupt_file_heals_on_get_or_create() {
        Config.CreateFile("telemetry-device.json", "{ not json");

        var first  = TelemetryDeviceId.GetOrCreate(Config.Root);
        var second = TelemetryDeviceId.GetOrCreate(Config.Root);

        await Assert.That(first).IsNotNull();
        await Assert.That(second).IsEqualTo(first);
        await Assert.That(TelemetryDeviceId.ReadPersisted(Config.Root)).IsEqualTo(first);
    }

    // GetOrCreate has no notion of "enabled" at all — the file it owns doesn't carry that field, and
    // re-checking it here would break KCAP_TELEMETRY=1 overriding a persisted opt-out. Calling it
    // directly always mints/returns an id, full stop.
    [Test]
    public async Task Get_or_create_is_unaffected_by_telemetry_state() {
        TelemetryState.SetEnabled(false, Config.Root);

        var id = TelemetryDeviceId.GetOrCreate(Config.Root);

        await Assert.That(id).IsNotNull();
    }

    /// <summary>Usage data switched off and on again reports as the same device.</summary>
    [Test]
    public async Task Switching_usage_data_off_and_on_keeps_the_device_id() {
        var id = TelemetryDeviceId.GetOrCreate(Config.Root);
        await Assert.That(id).IsNotNull();

        TelemetryState.SetEnabled(false, Config.Root);
        await Assert.That(TelemetryDeviceId.ReadPersisted(Config.Root)).IsEqualTo(id);

        TelemetryState.SetEnabled(true, Config.Root);
        await Assert.That(TelemetryDeviceId.GetOrCreate(Config.Root)).IsEqualTo(id);
    }

    [Test]
    public async Task Set_enabled_true_preserves_existing_device_id() {
        var id = TelemetryDeviceId.GetOrCreate(Config.Root);

        TelemetryState.SetEnabled(true, Config.Root);

        await Assert.That(TelemetryDeviceId.ReadPersisted(Config.Root)).IsEqualTo(id);
    }
}
