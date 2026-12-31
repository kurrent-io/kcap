namespace Capacitor.Cli.Core;

/// <summary>Wire tokens for <see cref="StorageProblem.Kind"/>, compared literally by every client, so they never change.</summary>
public static class StorageProblemKinds {
    public const string Full   = "full";
    public const string Denied = "denied";
}
