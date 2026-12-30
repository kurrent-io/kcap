using Capacitor.Cli.Daemon.Harness.MistralVibe;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.MistralVibe;

public class MistralVibeReviewerCapabilityTests {
    [Test]
    public async Task The_operator_switch_is_checked_before_the_version() {
        await Assert.That(MistralVibeReviewerCapability.Decide(operatorEnabled: false, installedVersion: null, minimumVersion: null))
            .IsEqualTo(MistralVibeReviewerDecision.Disabled);
    }

    [Test]
    [Arguments("3.2.4", "3.2.4", nameof(MistralVibeReviewerDecision.Allowed))]
    [Arguments("3.3.0", "3.2.4", nameof(MistralVibeReviewerDecision.Allowed))]
    [Arguments("3.0.1", "3.2.4", nameof(MistralVibeReviewerDecision.VersionBelowMinimum))]
    [Arguments("3.2.4", null,    nameof(MistralVibeReviewerDecision.VersionNoMinimum))]
    [Arguments(null,    "3.2.4", nameof(MistralVibeReviewerDecision.VersionUnresolved))]
    public async Task An_enabled_reviewer_needs_a_build_at_or_above_the_minimum(string? installed, string? minimum, string expected) {
        await Assert.That(MistralVibeReviewerCapability.Decide(operatorEnabled: true, installed, minimum).ToString()).IsEqualTo(expected);
    }

    [Test]
    public async Task The_disabled_reason_names_the_switch() {
        await Assert.That(MistralVibeReviewerCapability.DenialReason(MistralVibeReviewerDecision.Disabled, null, null))
            .Contains("KCAP_VIBE_UNATTENDED_REVIEWER");
    }
}
