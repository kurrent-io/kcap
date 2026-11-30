namespace Capacitor.Cli.Core.SharedWorkspaces;

/// <summary>Coded reasons, spelled "{code}: {detail}" as a launch failure and bare as an adopt refusal.</summary>
public static class SharedWorkspaceLaunchFailureCodes {
    public const string Unknown           = "shared_workspace_unknown";
    public const string Mismatch          = "shared_workspace_mismatch";
    public const string Borrowed          = "shared_workspace_borrowed";
    public const string HostNotResumable  = "host_not_resumable";
    public const string HostNotOwned      = "host_not_owned";
    public const string PathAlreadyShared = "path_already_shared";
}
