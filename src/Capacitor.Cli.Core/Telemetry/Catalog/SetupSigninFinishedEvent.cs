using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <param name="HasWorkspace">Null when sign-in did not succeed, or worked but listing the account's workspaces failed.</param>
/// <param name="Duration">Null when no sign-in start was seen in this process.</param>
public sealed record SetupSigninFinishedEvent(
        EventResult Result, SigninProvider Provider, SigninErrorKind? ErrorKind, bool? HasWorkspace,
        DurationBucket? Duration) : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "setup_signin_finished",
        Question: "Does sign-in succeed, per provider, and do people land with a workspace?",
        Sources: "cli, desktop",
        Fires: "Sign-in settles.",
        MustNotFire: "On a token refresh.",
        Properties: [
            CatalogProperties.Result("Whether the user signed in."),
            CatalogProperties.Enum<SigninProvider>("provider", "The identity provider.", p => p.Wire()),
            CatalogProperties.Enum<SigninErrorKind>("error_kind", "Why sign-in did not succeed.", k => k.Wire()),
            CatalogProperties.Bool("has_workspace", "Whether the account has a workspace to land in; absent when sign-in did not succeed or listing them failed."),
            CatalogProperties.Duration("How long sign-in took from opening."),
        ],
        Volume: "< 1 per device per day.",
        ReadBy: "Sign-in health.");

    public string Name => Spec.Name;

    public JsonObject Properties() {
        var props = new JsonObject {
            ["result"]   = Result.Wire(),
            ["provider"] = Provider.Wire(),
        };
        if (Result == EventResult.Success && HasWorkspace is { } hasWorkspace) props["has_workspace"] = hasWorkspace;
        if (ErrorKind is { } kind) props["error_kind"] = kind.Wire();
        if (Duration is { } duration) props["duration_bucket"] = duration.Wire();
        return props;
    }
}
