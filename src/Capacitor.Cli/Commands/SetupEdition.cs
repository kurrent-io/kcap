using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.Cli.Commands;

/// <summary>The terminal's copy of the desktop app's first screen, with its labels and its telemetry values.</summary>
static class SetupEdition {
    public enum Choice { Local, Cloud, Existing }

    public const string LocalLabel    = "For you, locally";
    public const string CloudLabel    = "For your team, cloud";
    public const string ExistingLabel = "Already have a workspace?";

    public static string Label(Choice choice) => choice switch {
        Choice.Local => LocalLabel,
        Choice.Cloud => CloudLabel,
        _            => ExistingLabel,
    };

    public static SetupEditionChoice Telemetry(Choice choice) => choice switch {
        Choice.Local => SetupEditionChoice.Local,
        Choice.Cloud => SetupEditionChoice.Cloud,
        _            => SetupEditionChoice.ExistingWorkspace,
    };

    /// <summary>kcap-web's sign-up, on the Team plan: creating a cloud workspace is kcap-web's job end to end.</summary>
    public static string SignUpUrl(AuthEndpoints endpoints) => $"{endpoints.SignupUrl.TrimEnd('/')}/get-started?tier=team";
}
