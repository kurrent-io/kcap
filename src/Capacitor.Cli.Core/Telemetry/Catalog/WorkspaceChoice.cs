namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>The answer to setup's offer to create a workspace: create one, decline, or point at an existing one.</summary>
public enum WorkspaceChoice { Create, Decline, Existing }

public static class WorkspaceChoices {
    public static string Wire(this WorkspaceChoice choice) => choice switch {
        WorkspaceChoice.Create  => "create",
        WorkspaceChoice.Decline => "decline",
        _                       => "existing",
    };
}
