using Capacitor.Cli.Core.Handoff;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;

namespace Capacitor.Client.Tests.Unit;

public class HandoffProbeTests {
    static readonly HandoffLaunchStart Start = new(
        "", "abc1234def", nameof(HandoffCheckout.CheckoutBranch), "feature", null, nameof(HandoffSource.Branch),
        nameof(HandoffDetachReason.None), null, false, null, null);

    static HandoffContextDto Context(HandoffPullRequestDto? pr = null) => new("sess-1", "kurrent-io", "app", "recorded", pr, null);

    static HandoffPullRequestDto Pr(bool? fork, string? owner = null, string? repo = null) => new(7, null, null, "fix", null, owner, repo, fork);

    static HandoffProbe.Plan Plan(params string[] checkouts) =>
        new(checkouts, "kurrent-io", "app", new("feature", null, false, null, null), ["c1"]);

    static Func<HandoffProbeRequestDto, CancellationToken, Task<HandoffProbeReplyDto?>> Replies(
            Dictionary<string, HandoffProbeReplyDto?> byCheckout, List<HandoffProbeRequestDto>? asked = null) =>
        (request, _) => {
            asked?.Add(request);
            return Task.FromResult(byCheckout[request.RepoPath]);
        };

    [Test]
    public async Task A_verified_forks_head_is_the_target() {
        var target = HandoffProbe.TargetFor(Context(Pr(true, "someone", "app")), "recorded");

        await Assert.That(target).IsEqualTo(new HandoffProbe.Target("fix", 7, true, "someone", "app"));
    }

    [Test]
    public async Task A_head_in_the_sessions_own_repository_is_the_target() {
        var target = HandoffProbe.TargetFor(Context(Pr(false, "Kurrent-IO", "APP")), "recorded");

        await Assert.That(target).IsEqualTo(new HandoffProbe.Target("fix", 7, false, null, null));
    }

    [Test]
    public async Task A_head_the_server_could_not_classify_falls_back_to_the_recorded_branch() {
        var target = HandoffProbe.TargetFor(Context(Pr(null)), "recorded");

        await Assert.That(target).IsEqualTo(new HandoffProbe.Target("recorded", null, false, null, null));
    }

    [Test]
    public async Task A_probe_sends_the_target_and_the_sessions_commits_and_answers_the_start() {
        List<HandoffProbeRequestDto> asked = [];

        var verdict = await HandoffProbe.ProbeAsync(Plan("/src/app"), localOnly: true,
            Replies(new() { ["/src/app"] = new(null, null, Start, nameof(HandoffCompleteness.PartlyMissing), ["c1"]) }, asked), CancellationToken.None);

        await Assert.That(verdict).IsEqualTo(new HandoffProbe.Verdict(null, "/src/app", Start, nameof(HandoffCompleteness.PartlyMissing), verdict.MissingCommits));
        await Assert.That(verdict.MissingCommits).IsEquivalentTo(["c1"]);
        await Assert.That(asked[0]).IsEqualTo(asked[0] with { RepoOwner = "kurrent-io", RepoName = "app", Branch = "feature", LocalOnly = true });
        await Assert.That(asked[0].SessionCommits).IsEquivalentTo(["c1"]);
    }

    [Test]
    public async Task A_checkout_refused_as_the_wrong_repository_or_out_of_bounds_moves_on_to_the_next() {
        List<HandoffProbeRequestDto> asked = [];

        var verdict = await HandoffProbe.ProbeAsync(Plan("/a", "/b", "/c"), localOnly: true, Replies(new() {
            ["/a"] = new(HandoffRefusals.RepoMismatch, null, null, null, null),
            ["/b"] = new(HandoffRefusals.RepoNotAllowed, null, null, null, null),
            ["/c"] = new(null, null, Start, null, null),
        }, asked), CancellationToken.None);

        await Assert.That(asked.Select(request => request.RepoPath)).IsEquivalentTo(["/a", "/b", "/c"]);
        await Assert.That(verdict.Checkout).IsEqualTo("/c");
        await Assert.That(verdict.Start).IsEqualTo(Start);
    }

    [Test]
    public async Task Every_checkout_refused_answers_the_first_refusal() {
        var verdict = await HandoffProbe.ProbeAsync(Plan("/a", "/b"), localOnly: true, Replies(new() {
            ["/a"] = new(HandoffRefusals.RepoNotAllowed, null, null, null, null),
            ["/b"] = new(HandoffRefusals.RepoMismatch, null, null, null, null),
        }), CancellationToken.None);

        await Assert.That(verdict).IsEqualTo(new HandoffProbe.Verdict(HandoffProbe.NotAllowed, "/a"));
    }

    [Test]
    public async Task Any_other_refusal_settles_it_as_an_invalid_target() {
        var verdict = await HandoffProbe.ProbeAsync(Plan("/a", "/b"), localOnly: true, Replies(new() {
            ["/a"] = new(HandoffRefusals.InvalidTarget, null, null, null, null),
        }), CancellationToken.None);

        await Assert.That(verdict.Refusal).IsEqualTo(HandoffProbe.InvalidTarget);
    }

    [Test]
    [Arguments(true, HandoffProbe.CheckoutUnreadable)]
    [Arguments(false, HandoffProbe.OriginOffline)]
    public async Task A_failed_git_read_is_the_checkout_on_a_local_probe_and_origin_otherwise(bool localOnly, string refusal) {
        var verdict = await HandoffProbe.ProbeAsync(Plan("/a"), localOnly, Replies(new() {
            ["/a"] = new(null, "fatal: unable to access 'https://github.com/kurrent-io/app/': Could not resolve host", null, null, null),
        }), CancellationToken.None);

        await Assert.That(verdict.Refusal).IsEqualTo(refusal);
        await Assert.That(verdict.FetchError).IsNotNull();
    }

    [Test]
    [Arguments(true, true)]
    [Arguments(false, false)]
    public async Task Only_a_local_probe_can_leave_the_start_to_origin(bool localOnly, bool needsOrigin) {
        var verdict = await HandoffProbe.ProbeAsync(Plan("/a"), localOnly, Replies(new() {
            ["/a"] = new(null, null, null, null, null, NeedsOrigin: true),
        }), CancellationToken.None);

        await Assert.That(verdict.NeedsOrigin).IsEqualTo(needsOrigin);
        await Assert.That(verdict.Refusal).IsEqualTo(needsOrigin ? null : HandoffProbe.ProbeFailed);
    }

    [Test]
    public async Task A_daemon_that_does_not_answer_is_a_failed_probe() {
        var verdict = await HandoffProbe.ProbeAsync(Plan("/a"), localOnly: true, (_, _) => throw new IOException("pipe closed"), CancellationToken.None);

        await Assert.That(verdict.Refusal).IsEqualTo(HandoffProbe.ProbeFailed);
    }

    [Test]
    [Arguments("fatal: Authentication failed for 'https://github.com/x/y'", HandoffProbe.OriginSignIn)]
    [Arguments("fatal: unable to access: Operation timed out after 30000 ms", HandoffProbe.OriginTimedOut)]
    [Arguments("ssh: connect to host github.com port 22: Connection refused", HandoffProbe.OriginOffline)]
    [Arguments("fatal: unable to access 'https://github.com/x/y/': The requested URL returned error: 500", HandoffProbe.OriginUnreadable)]
    [Arguments("fatal: something else", HandoffProbe.OriginUnreadable)]
    [Arguments(null, HandoffProbe.OriginUnreadable)]
    public async Task A_failed_read_of_origin_is_classified_by_what_git_said(string? detail, string refusal) =>
        await Assert.That(HandoffProbe.OriginFailure(detail)).IsEqualTo(refusal);
}
