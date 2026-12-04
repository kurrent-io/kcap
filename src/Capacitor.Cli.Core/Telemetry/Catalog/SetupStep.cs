namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>A page of the desktop setup wizard.</summary>
public enum SetupStep { Edition, Install, SignIn, Harnesses, Intelligence, Import, Privacy, Done, Other }

public static class SetupSteps {
    public static string Wire(this SetupStep step) => step switch {
        SetupStep.Edition      => "edition",
        SetupStep.Install      => "install",
        SetupStep.SignIn       => "signin",
        SetupStep.Harnesses    => "harnesses",
        SetupStep.Intelligence => "intelligence",
        SetupStep.Import       => "import",
        SetupStep.Privacy      => "privacy",
        SetupStep.Done         => "done",
        _                      => "other",
    };
}
