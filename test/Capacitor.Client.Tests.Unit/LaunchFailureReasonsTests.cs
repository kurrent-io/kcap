namespace Capacitor.Client.Tests.Unit;

public class LaunchFailureReasonsTests {
    [Test]
    public async Task Only_a_ref_that_resolves_nowhere_counts_as_missing() {
        await Assert.That(LaunchFailureReasons.IsMissingBaseRef("invalid_base_ref: x")).IsTrue();
        await Assert.That(LaunchFailureReasons.IsMissingBaseRef("git fetch origin x:y failed: fatal: couldn't find remote ref x")).IsTrue();
        await Assert.That(LaunchFailureReasons.IsMissingBaseRef("git fetch origin x:y failed: fatal: unable to access")).IsFalse();
        await Assert.That(LaunchFailureReasons.IsMissingBaseRef("launch_denied_by_owner: default")).IsFalse();
    }

    [Test]
    [Arguments("launch_denied_by_owner: prompt_timeout", "denied_by_owner")]
    [Arguments("Daemon 'box' is full (4 of 4 in use)", "at_capacity")]
    [Arguments("Daemon 'box' is at capacity.", "at_capacity")]
    [Arguments("At max capacity (4)", "at_capacity")]
    [Arguments("invalid_base_ref: nope", "missing_base_ref")]
    [Arguments("An unexpected error occurred invoking 'RequestLaunchAgentV2' on the server. HubException: Daemon 'box' is at capacity.", "at_capacity")]
    [Arguments("Repo path does not exist: /nowhere", "other")]
    public async Task A_reason_reads_as_its_kind(string reason, string code) {
        await Assert.That(LaunchFailureReasons.Code(reason)).IsEqualTo(code);
    }
}
