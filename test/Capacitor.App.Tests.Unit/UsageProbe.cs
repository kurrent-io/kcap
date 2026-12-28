using System.Text.Json.Nodes;
using Capacitor.App.Services;
using Capacitor.Cli.Core.Telemetry;

namespace Capacitor.App.Tests.Unit;

/// A live desktop facade over a config root of its own, recording what <see cref="Usage"/> sends. Throws when
/// the environment turns telemetry off, so a test expecting nothing cannot pass on a dead facade.
sealed class UsageProbe : IDisposable {
    readonly TempConfigRoot _config = new("usage");
    readonly CliTelemetry   _telemetry;

    public RecordingTelemetrySink Sink { get; } = new();

    public DesktopUsage Usage { get; }

    public UsageProbe() {
        var telemetry = CliTelemetry.Start(
            TelemetryStartup.ForDesktopApp(null, "https://signup.example"), _config.Root, TimeProvider.System, () => Sink);
        TelemetryTestGuards.AssertEnabled("app", _config.Root, telemetry);
        _telemetry = telemetry;
        Usage      = new DesktopUsage(telemetry);
    }

    /// The properties of each event sent under <paramref name="name"/>, in order.
    public IReadOnlyList<JsonObject> Sent(string name) {
        _telemetry.SettleEagerCaptures().GetAwaiter().GetResult();

        return [.. Sink.Events.Where(e => e.Name == name).Select(e => e.Properties)];
    }

    public const string Absent = "(absent)";

    /// <paramref name="key"/> of each event sent under <paramref name="name"/>, or <see cref="Absent"/>.
    public IReadOnlyList<string> Values(string name, string key) =>
        [.. Sent(name).Select(p => p[key] is { } value ? value.ToJsonString().Trim('"') : Absent)];

    public void Dispose() => _config.Dispose();
}
