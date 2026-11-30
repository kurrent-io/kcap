namespace Capacitor.Cli.Core.ContextLog;

/// <summary>The outcome tokens of a seed or log read, spelled as the server spells them.</summary>
public static class ContextLogReadOutcomes {
    public const string Ok         = "ok";
    public const string NoGrant    = "no_grant";
    public const string NotVisible = "not_visible";
    public const string BadCursor  = "bad_cursor";
}
