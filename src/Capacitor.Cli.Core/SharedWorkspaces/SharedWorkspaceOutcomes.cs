namespace Capacitor.Cli.Core.SharedWorkspaces;

/// <summary>A release answering <c>held</c> means the tree goes when its last agent exits; <c>unknown</c> means nothing was held under that id.</summary>
public static class SharedWorkspaceOutcomes {
    public const string Held        = "held";
    public const string Refused     = "refused";
    public const string Released    = "released";
    public const string KeptUnsaved = "kept_unsaved";
    public const string Unknown     = "unknown";
}
