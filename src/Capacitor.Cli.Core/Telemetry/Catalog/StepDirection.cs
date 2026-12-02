namespace Capacitor.Cli.Core.Telemetry.Catalog;

public enum StepDirection { Forward, Back }

public static class StepDirections {
    public static string Wire(this StepDirection direction) => direction == StepDirection.Back ? "back" : "forward";
}
