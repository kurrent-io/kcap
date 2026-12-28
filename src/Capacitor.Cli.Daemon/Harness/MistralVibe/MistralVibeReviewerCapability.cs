using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.MistralVibe;

/// <summary>
/// Whether this daemon may run Mistral Vibe as an unattended review-flow reviewer. Enabled by default,
/// like the other gated reviewers; the switch is an opt-out.
///
/// <para>The reviewer's guards are behaviour of the installed build: Vibe ranking its environment above its
/// config files, honouring the approval mode and tool list set there, and naming a call in
/// <c>_meta.tool_name</c>. So a build older than the recorded minimum is refused, and an upgrade needs no
/// action.</para>
/// </summary>
internal static class MistralVibeReviewerCapability {
    static readonly ConsentAndMinimumGate<MistralVibeReviewerDecision> Gate = new(
        allowed:             MistralVibeReviewerDecision.Allowed,
        disabled:            MistralVibeReviewerDecision.Disabled,
        versionUnresolved:   MistralVibeReviewerDecision.VersionUnresolved,
        versionNoMinimum:    MistralVibeReviewerDecision.VersionNoMinimum,
        versionBelowMinimum: MistralVibeReviewerDecision.VersionBelowMinimum,
        versionIncomparable: MistralVibeReviewerDecision.VersionIncomparable);

    internal static MistralVibeReviewerDecision Decide(bool operatorEnabled, string? installedVersion, string? minimumVersion) =>
        Gate.Decide(operatorEnabled, installedVersion, minimumVersion);

    internal static string DenialReason(MistralVibeReviewerDecision decision, string? installedVersion, string? minimumVersion) =>
        decision switch {
            MistralVibeReviewerDecision.Disabled =>
                "mistral_vibe_unattended_reviewer_disabled: this daemon has explicitly disabled Mistral Vibe as an unattended "
              + "review-flow reviewer. Unset KCAP_VIBE_UNATTENDED_REVIEWER in the daemon's environment (not on "
              + "the server) to restore the default, which is enabled, or set it to 1.",
            MistralVibeReviewerDecision.VersionUnresolved =>
                "mistral_vibe_reviewer_version_unresolved: the installed Mistral Vibe version could not be determined, so it "
              + "cannot be compared against this daemon's recorded minimum.",
            MistralVibeReviewerDecision.VersionNoMinimum =>
                "mistral_vibe_reviewer_version_no_minimum: this daemon has no recorded minimum Mistral Vibe version. A daemon "
              + "records one at startup, so check that `vibe-acp --version` succeeds for the daemon user and "
              + "restart, or run `kcap daemon reviewer affirm --vendor mistral-vibe`.",
            MistralVibeReviewerDecision.VersionIncomparable =>
                $"mistral_vibe_reviewer_version_incomparable: Mistral Vibe {Describe(installedVersion)} and this daemon's recorded "
              + $"minimum {Describe(minimumVersion)} cannot be ordered. Record the installed build with "
              + "`kcap daemon reviewer affirm --vendor mistral-vibe`.",
            MistralVibeReviewerDecision.VersionBelowMinimum =>
                $"mistral_vibe_reviewer_version_below_minimum: Mistral Vibe {Describe(installedVersion)} is installed but this "
              + $"daemon's recorded minimum is {Describe(minimumVersion)}. The reviewer depends on the build "
              + "honouring the approval mode it is launched with, so an older build is refused. Upgrade Mistral Vibe, or lower "
              + "the minimum with `kcap daemon reviewer affirm --vendor mistral-vibe`.",
            MistralVibeReviewerDecision.Allowed =>
                throw new ArgumentOutOfRangeException(nameof(decision), decision, "Allowed is not a denial and has no reason.")
        };

    static string Describe(string? version) => ReviewerVersionAffirmations.Describe(version);
}
