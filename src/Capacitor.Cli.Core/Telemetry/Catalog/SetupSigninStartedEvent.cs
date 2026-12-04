using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

public sealed record SetupSigninStartedEvent(SigninMode Mode, SigninProvider Provider) : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "setup_signin_started",
        Question: "Denominator for sign-in.",
        Sources: "cli, desktop",
        Fires: "Sign-in opens.",
        MustNotFire: "On a token refresh.",
        Properties: [
            CatalogProperties.Enum<SigninMode>("mode", "How the sign-in authenticates.", m => m.Wire()),
            CatalogProperties.Enum<SigninProvider>("provider", "The identity provider; `other` while a pasted server has not said.", p => p.Wire()),
        ],
        Volume: "< 1 per device per day.",
        ReadBy: "Sign-in health.");

    public string Name => Spec.Name;

    public JsonObject Properties() => new() {
        ["mode"]     = Mode.Wire(),
        ["provider"] = Provider.Wire(),
    };
}
