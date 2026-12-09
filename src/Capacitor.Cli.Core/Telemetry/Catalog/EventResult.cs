namespace Capacitor.Cli.Core.Telemetry.Catalog;

public enum EventResult { Success, Empty, Error, Cancelled }

public static class EventResults {
    public static string Wire(this EventResult result) => result switch {
        EventResult.Success => "success",
        EventResult.Empty   => "empty",
        EventResult.Error   => "error",
        _                   => "cancelled",
    };
}
