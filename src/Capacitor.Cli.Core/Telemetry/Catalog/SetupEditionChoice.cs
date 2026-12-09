namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>The edition picked on setup's first question.</summary>
public enum SetupEditionChoice { Local, Cloud, ExistingWorkspace }

public static class SetupEditionChoices {
    public static string Wire(this SetupEditionChoice choice) => choice switch {
        SetupEditionChoice.Local => "local",
        SetupEditionChoice.Cloud => "cloud",
        _                        => "existing_workspace",
    };
}
