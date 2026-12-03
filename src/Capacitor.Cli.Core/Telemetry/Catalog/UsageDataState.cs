namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>What usage data was switched to.</summary>
public enum UsageDataState { Off, On }

public static class UsageDataStates {
    public static string Wire(this UsageDataState state) => state == UsageDataState.On ? "on" : "off";
}
