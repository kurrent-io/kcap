using Capacitor.Cli.Core;
using Capacitor.Cli.Core.RepoEvidence;
using Capacitor.Cli.Recording.PrDetection;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Recording.Tests.Unit;

public class WatchCreatedPullRequestTests {
    static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);

    static string CreatedLine(int number) =>
        $$"""{"type":"user","toolUseResult":{"stdout":"https://github.com/kurrent-io/kcap-cli/pull/{{number}}\n","gitOperation":{"pr":{"number":{{number}},"url":"https://github.com/kurrent-io/kcap-cli/pull/{{number}}","action":"created"""
      + "\"}}}}";

    static void Observe(WatchState state, string line) =>
        TranscriptRecorder.ObserveCreatedPullRequest(state, "claude", CreatedPullRequestAdapters.For("claude")!, line);

    static CreatedPullRequest Created(int number) => new("kurrent-io", "kcap-cli", number, $"https://github.com/kurrent-io/kcap-cli/pull/{number}");

    static Task Link(WatchState state, Func<CreatedPullRequest, TimeSpan, Task<PrInfo?>> describe, Func<RepositoryPayload, CancellationToken, Task<bool>> post,
        bool lastChance = false, TimeSpan? budget = null) =>
        Link(state, describe, (pr, _, token) => post(pr, token), lastChance, budget);

    static Task Link(WatchState state, Func<CreatedPullRequest, TimeSpan, Task<PrInfo?>> describe, Func<RepositoryPayload, bool, CancellationToken, Task<bool>> post,
        bool lastChance = false, TimeSpan? budget = null) =>
        RecorderHousekeeping.LinkCreatedPullRequestsAsync(state, describe, post, budget ?? Budget, TimeProvider.System, CancellationToken.None, lastChance, () => { });

    static Task<PrInfo?> Hangs(CreatedPullRequest _, TimeSpan __) => new TaskCompletionSource<PrInfo?>().Task;

    static Task<PrInfo?> Describes(CreatedPullRequest pr, TimeSpan _) =>
        Task.FromResult<PrInfo?>(new PrInfo(pr.Number, $"Title {pr.Number}", pr.Url, $"head-{pr.Number}"));

    // Stacked PRs from one worktree are both linked, whichever branch is checked out.
    [Test]
    public async Task Every_created_pr_is_posted_with_its_title_and_head() {
        var state = new WatchState();
        Observe(state, CreatedLine(1917));
        Observe(state, CreatedLine(1918));
        var posted = new List<RepositoryPayload>();

        await Link(state, Describes, (pr, _) => { posted.Add(pr); return Task.FromResult(true); });

        await Assert.That(posted.Select(p => $"{p.Owner}/{p.RepoName}#{p.PrNumber} {p.PrTitle} {p.PrHeadRef}"))
            .IsEquivalentTo(["kurrent-io/kcap-cli#1917 Title 1917 head-1917", "kurrent-io/kcap-cli#1918 Title 1918 head-1918"]);
        await Assert.That(state.PendingCreatedPullRequests).IsEmpty();
        await Assert.That(state.LinkedPullRequests).Contains(("kurrent-io", "kcap-cli", 1918));
    }

    // The server records a link without a branch as one on main, over the branch the session showed.
    [Test]
    public async Task A_pr_gh_cannot_describe_waits_for_a_later_pass() {
        var state = new WatchState();
        Observe(state, CreatedLine(1917));
        var posted = 0;

        await Link(state, (_, _) => throw new InvalidOperationException("gh missing"), (_, _) => { posted++; return Task.FromResult(true); });

        await Assert.That(posted).IsEqualTo(0);
        await Assert.That(state.PendingCreatedPullRequests).IsEquivalentTo([Created(1917)]);
    }

    [Test]
    public async Task On_the_last_chance_a_pr_gh_cannot_describe_is_linked_by_its_url() {
        var state = new WatchState();
        Observe(state, CreatedLine(1917));
        var posted = new List<RepositoryPayload>();

        await Link(state, (_, _) => throw new InvalidOperationException("gh missing"), (pr, _) => { posted.Add(pr); return Task.FromResult(true); }, lastChance: true);

        await Assert.That(posted.Single().PrUrl).IsEqualTo("https://github.com/kurrent-io/kcap-cli/pull/1917");
        await Assert.That(posted.Single().PrTitle).IsNull();
    }

    static readonly DateTimeOffset ClaimedAt = new(2026, 11, 26, 12, 53, 4, TimeSpan.Zero);

    static string UnconfirmedLine(int number) =>
        $$"""{"type":"user","timestamp":"{{ClaimedAt:O}}","toolUseResult":{"stdout":"[{\"number\":{{number}},\"url\":\"https://github.com/kurrent-io/kcap-cli/pull/{{number}}\"}]","gitOperation":{"pr":{"number":{{number}},"url":"https://github.com/kurrent-io/kcap-cli/pull/{{number}}","action":"created"""
      + "\"}}}}";

    static Func<CreatedPullRequest, TimeSpan, Task<PrInfo?>> DescribesCreatedAt(DateTimeOffset created) =>
        (pr, _) => Task.FromResult<PrInfo?>(new PrInfo(pr.Number, $"Title {pr.Number}", pr.Url, $"head-{pr.Number}", created));

    // GitHub's creation time confirms a create the output did not show; a fixture grep names a PR made long before.
    [Test]
    [Arguments(-600, true)]
    [Arguments(30, true)]
    [Arguments(-86_400, false)]
    [Arguments(300, false)]
    public async Task An_unconfirmed_pr_links_only_when_github_created_it_just_before_the_claim(int createdSecondsFromClaim, bool links) {
        var state = new WatchState();
        Observe(state, UnconfirmedLine(3105));
        var posted = 0;

        await Link(state, DescribesCreatedAt(ClaimedAt.AddSeconds(createdSecondsFromClaim)), (_, _) => { posted++; return Task.FromResult(true); });

        await Assert.That(posted).IsEqualTo(links ? 1 : 0);
        await Assert.That(state.PendingCreatedPullRequests).IsEmpty();
    }

    [Test]
    public async Task On_the_last_chance_an_unconfirmed_pr_gh_cannot_describe_is_not_linked() {
        var state = new WatchState();
        Observe(state, UnconfirmedLine(3105));
        var posted = 0;

        await Link(state, (_, _) => throw new InvalidOperationException("gh missing"), (_, _) => { posted++; return Task.FromResult(true); }, lastChance: true);

        await Assert.That(posted).IsEqualTo(0);
    }

    // A create is confirmed by its output, or by GitHub dating it just before the claim.
    [Test]
    public async Task A_confirmed_create_is_posted_as_created_in_the_session() {
        var state = new WatchState();
        Observe(state, CreatedLine(1917));
        Observe(state, UnconfirmedLine(3105));
        var posted = new List<string>();

        await Link(state, DescribesCreatedAt(ClaimedAt.AddMinutes(-1)), (pr, createdInSession, _) => {
            posted.Add($"#{pr.PrNumber} {createdInSession}");
            return Task.FromResult(true);
        });

        await Assert.That(posted).IsEquivalentTo(["#1917 True", "#3105 True"]);
    }

    // gh adds only the title and head; the create's output already confirmed it.
    [Test]
    public async Task A_pr_linked_by_its_url_on_the_last_chance_is_posted_as_created_in_the_session() {
        var state = new WatchState();
        Observe(state, CreatedLine(1917));
        bool? createdInSession = null;

        await Link(state, (_, _) => throw new InvalidOperationException("gh missing"), (_, created, _) => {
            createdInSession = created;
            return Task.FromResult(true);
        }, lastChance: true);

        await Assert.That(createdInSession).IsTrue();
    }

    // A shutdown pass has three seconds and no later attempt: a hung gh must not take them all.
    [Test]
    public async Task A_hung_lookup_leaves_the_last_chance_time_to_post() {
        var state = new WatchState();
        Observe(state, CreatedLine(1917));
        var posted = 0;

        await Link(state, Hangs, (_, token) => { token.ThrowIfCancellationRequested(); posted++; return Task.FromResult(true); },
            lastChance: true, budget: TimeSpan.FromMilliseconds(400));

        await Assert.That(posted).IsEqualTo(1);
        await Assert.That(state.PendingCreatedPullRequests).IsEmpty();
    }

    // A PR whose post eats the whole pass must not keep the ones queued after it from their turn.
    [Test]
    public async Task A_pr_that_runs_out_the_pass_moves_behind_the_rest() {
        var state = new WatchState();
        Observe(state, CreatedLine(1917));
        Observe(state, CreatedLine(1918));

        await Link(state, Describes, async (pr, token) => {
            if (pr.PrNumber == 1917) await Task.Delay(Timeout.Infinite, token);
            return true;
        }, budget: TimeSpan.FromMilliseconds(400));

        await Assert.That(state.PendingCreatedPullRequests.Select(p => p.Number)).IsEquivalentTo([1918, 1917], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_rejected_post_stays_pending_for_the_next_pass() {
        var state = new WatchState();
        Observe(state, CreatedLine(1917));

        await Link(state, Describes, (_, _) => Task.FromResult(false));

        await Assert.That(state.PendingCreatedPullRequests).IsEquivalentTo([Created(1917)]);
        await Assert.That(state.LinkedPullRequests).IsEmpty();
    }

    // The secondary-checkout probe may already have linked it, and a replay sees the line again.
    [Test]
    public async Task A_pr_already_linked_is_neither_queued_nor_posted_again() {
        var state = new WatchState();
        state.LinkedPullRequests.Add(("kurrent-io", "kcap-cli", 1917));
        Observe(state, CreatedLine(1917));
        Observe(state, CreatedLine(1918));
        Observe(state, CreatedLine(1918));

        await Assert.That(state.PendingCreatedPullRequests).IsEquivalentTo([Created(1918)]);
    }

    // A call made before a restart and answered after it: the replay must rebuild the pending call, or the answer
    // that follows the cursor finds nothing to pair with.
    [Test]
    public async Task A_replayed_call_pairs_with_a_result_after_the_cursor() {
        var state = new WatchState();
        var log   = new List<string>();

        TranscriptRecorder.CreatedPullRequestsReplay(state, "split", SplitAdapter.Instance).OnLine("call\tc1\tgh pr create --fill");
        TranscriptRecorder.ObserveCreatedPullRequest(state, "split", SplitAdapter.Instance, "result\tc1\thttps://github.com/kurrent-io/kcap-cli/pull/1917", log.Add);

        await Assert.That(state.PendingCreatedPullRequests).IsEquivalentTo([Created(1917)]);
        await Assert.That(log.Single()).Contains("call c1");
    }

    [Test]
    public async Task A_vendor_without_an_adapter_links_nothing() {
        await Assert.That(CreatedPullRequestAdapters.For("no-such-vendor")).IsNull();
    }

    // Pi pairs a bash toolCall with its toolResult; a restart between them must not lose the pair.
    [Test]
    public async Task A_pi_create_answered_after_a_restart_is_queued() {
        var state = new WatchState();
        var pi    = CreatedPullRequestAdapters.For("pi")!;

        TranscriptRecorder.CreatedPullRequestsReplay(state, "pi", pi).OnLine(
            """{"type":"message","id":"a1","message":{"role":"assistant","content":[{"type":"toolCall","id":"call_pr","name":"bash","arguments":{"command":"gh pr create --fill"}}]}}""");
        TranscriptRecorder.ObserveCreatedPullRequest(state, "pi", pi,
            """{"type":"message","id":"r1","message":{"role":"toolResult","toolCallId":"call_pr","toolName":"bash","content":[{"type":"text","text":"https://github.com/kurrent-io/kcap-cli/pull/1917\n"}],"isError":false}}""");

        await Assert.That(state.PendingCreatedPullRequests).IsEquivalentTo([Created(1917)]);
    }

    sealed class SplitAdapter : ICreatedPullRequestAdapter {
        public static readonly SplitAdapter Instance = new();

        public void Observe(string line, CreatedPullRequestEvidence evidence) {
            var parts = line.Split('\t');
            if (parts[0] == "call") evidence.Call(parts[1], parts[2]);
            else evidence.Result(parts[1], parts[2], succeeded: true);
        }
    }
}
