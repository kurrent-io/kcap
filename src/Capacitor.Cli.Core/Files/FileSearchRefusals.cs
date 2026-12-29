namespace Capacitor.Cli.Core.Files;

public static class FileSearchRefusals {
    /// <summary>The query names a folder outside the agent's, which only its owner, or someone the owner lets send
    /// without approval, can search.</summary>
    public const string Outside = "outside_folder";
}
