namespace Capacitor.Cli.Core.Auth;

/// <summary>Whether a login to a known server reports its sign-in to the setup funnel, and as which mode. It is
/// reported once the server names its provider, so a server that needs no sign-in reports none.</summary>
public enum SigninReport {
    /// <summary>Not reported, for a caller that reports its own.</summary>
    None,

    /// <summary>Reported in the mode the sign-in runs in, browser or device.</summary>
    Detected,

    /// <summary>Reported as a pasted server's sign-in.</summary>
    Paste,
}
