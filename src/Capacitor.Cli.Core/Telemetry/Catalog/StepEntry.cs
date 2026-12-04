namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>How a wizard page was reached: by navigating, or by the wizard opening on it.</summary>
public enum StepEntry { Nav, Restore }

public static class StepEntries {
    public static string Wire(this StepEntry entry) => entry == StepEntry.Restore ? "restore" : "nav";
}
