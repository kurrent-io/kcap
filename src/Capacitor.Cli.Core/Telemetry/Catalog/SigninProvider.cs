namespace Capacitor.Cli.Core.Telemetry.Catalog;

public enum SigninProvider { GitHub, WorkOS, Other }

public static class SigninProviders {
    public static SigninProvider From(string provider) =>
        provider.Equals("GitHubApp", StringComparison.OrdinalIgnoreCase) || provider.Equals("github", StringComparison.OrdinalIgnoreCase)
            ? SigninProvider.GitHub
      : provider.Equals("workos", StringComparison.OrdinalIgnoreCase) ? SigninProvider.WorkOS
      : SigninProvider.Other;

    public static string Wire(this SigninProvider provider) => provider switch {
        SigninProvider.GitHub => "github",
        SigninProvider.WorkOS => "workos",
        _                     => "other",
    };
}
