namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>Why a sign-in did not succeed: the user or provider refused it, or it failed.</summary>
public enum SigninErrorKind { Denied, Failed }

public static class SigninErrorKinds {
    public static string Wire(this SigninErrorKind kind) => kind == SigninErrorKind.Denied ? "denied" : "failed";
}
