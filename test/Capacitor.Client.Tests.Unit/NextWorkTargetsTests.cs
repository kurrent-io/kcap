namespace Capacitor.Client.Tests.Unit;

public class NextWorkTargetsTests {
    [Test]
    [Arguments("wi:item-1", true)]
    [Arguments("le:end-1", true)]
    [Arguments("pr:kurrent-io/app#7", false)]
    [Arguments("", false)]
    [Arguments(null, false)]
    public async Task Only_work_items_and_loose_ends_are_launch_targets(string? key, bool target) =>
        await Assert.That(NextWorkTargets.IsLaunchTarget(key)).IsEqualTo(target);

    [Test]
    public async Task A_hub_refusal_gives_its_code_and_sentence() {
        var refusal = NextWorkTargets.Refusal(
            "An unexpected error occurred invoking 'RequestLaunchAgentV2' on the server. HubException: requested_checkout_unavailable: That checkout is not one of this item's repository on your daemons.");

        await Assert.That(refusal).IsEqualTo(("requested_checkout_unavailable", "That checkout is not one of this item's repository on your daemons."));
    }

    [Test]
    [Arguments("No connected daemon named 'laptop'.")]
    [Arguments("invalid_base_ref: The base ref main~ does not resolve.")]
    [Arguments("already_in_progress:no space")]
    public async Task Any_other_refusal_is_not_a_claims(string reason) =>
        await Assert.That(NextWorkTargets.Refusal(reason)).IsNull();
}
