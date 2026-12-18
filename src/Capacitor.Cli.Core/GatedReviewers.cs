using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core.Harness.Gemini;
using Capacitor.Cli.Core.Harness.Grok;
using Capacitor.Cli.Core.Harness.Kiro;
using Capacitor.Cli.Core.Harness.MistralVibe;
using Capacitor.Cli.Core.Harness.Muse;
using Capacitor.Cli.Core.Harness.OpenCode;
using Capacitor.Cli.Core.Harness.Pi;

namespace Capacitor.Cli.Core;

/// <summary>
/// One reviewer vendor that has BOTH an opt-out switch and an affirmable version floor.
///
/// <para><b>Lives in Core because three projects need the same list</b> and they cannot see each
/// other: the daemon reads <see cref="EnableEnvVar"/> to build its config, the CLI carries it into a
/// service unit, and the CLI's <c>daemon reviewer affirm</c> verb resolves a vendor by name.
/// <c>Capacitor.Cli</c> and <c>Capacitor.Cli.Daemon</c> both reference Core and neither references the
/// other, so Core is the only place a single list can sit.</para>
///
/// <para><b>Why a single list.</b> These switches are opt-OUTs: unset means the reviewer is enabled.
/// So the variable is the operator's only lever for turning one off, and a vendor that appears in the
/// daemon's apply loop but not in the service-unit allowlist is a reviewer that cannot be disabled on
/// the supported install path. One enumeration keeps the two from drifting.</para>
/// </summary>
/// <param name="Vendor">The vendor token, as it appears on the wire and in <c>--vendor</c>.</param>
/// <param name="DefaultBinary">The binary looked up on PATH when <paramref name="PathEnvVar"/> is
/// unset.</param>
/// <param name="PathEnvVar">Overrides where the vendor binary is found.</param>
/// <param name="EnableEnvVar">The opt-OUT switch. Non-nullable deliberately: an entry here without one
/// would put a null into the service-unit allowlist, and there is no such thing as a gated reviewer
/// with no way to turn it off.</param>
public sealed record GatedReviewer(
        string Vendor, string DefaultBinary, string PathEnvVar, string EnableEnvVar);

/// <summary>The registry. Adding an entry here is what wires a new gated reviewer everywhere.</summary>
public static class GatedReviewers {
    /// <summary>
    /// Every reviewer with an opt-out switch and an affirmable floor.
    ///
    /// <para>Order is the order an operator sees in <c>--vendor</c> usage text; nothing depends on
    /// it.</para>
    /// </summary>
    public static readonly GatedReviewer[] All = [
        For<KiroHarness>       ("KCAP_KIRO_UNATTENDED_REVIEWER"),
        For<GeminiHarness>     ("KCAP_GEMINI_UNATTENDED_REVIEWER"),
        For<AntigravityHarness>("KCAP_ANTIGRAVITY_UNATTENDED_REVIEWER"),
        For<OpenCodeHarness>   ("KCAP_OPENCODE_UNATTENDED_REVIEWER"),
        For<PiHarness>         ("KCAP_PI_UNATTENDED_REVIEWER"),
        For<GrokHarness>       ("KCAP_GROK_UNATTENDED_REVIEWER"),
        For<MuseHarness>       ("KCAP_MUSE_UNATTENDED_REVIEWER"),
        // The daemon launches the ACP server, and the path override names it, not the vibe command.
        For<MistralVibeHarness>("KCAP_VIBE_UNATTENDED_REVIEWER", MistralVibeHarness.AcpBinary)
    ];

    /// <summary>The opt-out switch is the only thing a row states for itself. The vendor token and its
    /// binary are the harness's unless the daemon launches another of its binaries; the path override is <see cref="HarnessOverrides"/>'s.</summary>
    static GatedReviewer For<TSelf>(string enableEnvVar, string? binary = null) where TSelf : IHarness<TSelf> =>
        new(TSelf.Id.VendorId, binary ?? TSelf.CliBinary, TSelf.Id.PathEnvVar, enableEnvVar);

    /// <summary>For usage text: <c>kiro | gemini | antigravity | opencode | pi | grok | muse | mistral-vibe</c>.</summary>
    public static string VendorList => string.Join(" | ", All.Select(r => r.Vendor));

    /// <summary>Case-insensitive lookup, null when the vendor is not gated (or not a vendor).</summary>
    public static GatedReviewer? Resolve(string? vendor) =>
        All.FirstOrDefault(r => string.Equals(r.Vendor, vendor, StringComparison.OrdinalIgnoreCase));
}
