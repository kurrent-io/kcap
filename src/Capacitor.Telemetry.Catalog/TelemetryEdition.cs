namespace Capacitor.Telemetry.Catalog;

public enum TelemetryEdition { Cloud, SelfHosted, Local, None }

public static class TelemetryEditions {
    public static string Wire(this TelemetryEdition edition) => edition switch {
        TelemetryEdition.Cloud      => "cloud",
        TelemetryEdition.SelfHosted => "self_hosted",
        TelemetryEdition.Local      => "local",
        _                           => "none",
    };

    public static TelemetryEdition? FromWire(string? wire) =>
        Enum.GetValues<TelemetryEdition>().Select(e => (TelemetryEdition?)e).FirstOrDefault(e => e!.Value.Wire() == wire);
}
