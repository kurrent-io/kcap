using Capacitor.Cli.Core.Harness.Kiro;
using Capacitor.Cli.Daemon.Acp;

namespace Capacitor.Cli.Daemon.Harness.Kiro;

/// <summary>How a hosted Kiro on Kiro Crew's engine differs from one on <c>kiro-cli</c>.</summary>
internal static class KiroCrewEngineLaunch {
    /// <summary>Without <c>--auth</c> the engine signs in with <c>KIRO_API_KEY</c>, else the token the Kiro IDE
    /// keeps. Crew's own sign-in is never read.</summary>
    public static string[] Argv(KiroCrewEngine engine) =>
        ["--experimental-wasm-modules", engine.ServerPath, "--transport=stdio"];

    /// <summary>The engine takes a model as a config option; <c>kiro-cli</c> is what translates <c>session/set_model</c>.</summary>
    public static IAcpModelSelector ModelSelector => ConfigOptionModelSelector.Instance;

    /// <summary>The engine has no <c>--trust-tools</c>, which the reviewer's containment is built on.</summary>
    public const string ReviewerRefusal =
        "kiro_reviewer_needs_kiro_cli: this machine has Kiro only through Kiro Crew, whose engine cannot limit "
      + "an unattended reviewer's tools. Install kiro-cli for the daemon user and run `kiro-cli login` to "
      + "review with Kiro here. Interactive Kiro agents are not affected.";

    public const string SignInHint =
        "sign in with the Kiro IDE, or install kiro-cli and run `kiro-cli login`, or set KIRO_API_KEY in the "
      + "kcap daemon's own environment and restart it (a daemon installed as a service does not take it from your shell)";

    const string SignInRequired = "SignInRequiredError";

    /// <summary>What to tell the user in place of the engine's own words, or null when it was not a sign-in failure.</summary>
    public static string? SignInMessage(AcpRpcException error) =>
        error.ErrorData?.Str("errorType") == SignInRequired
            ? $"Kiro is not signed in. kcap runs Kiro Crew's engine but does not use Crew's own sign-in. To fix it, {SignInHint}"
            : null;
}
