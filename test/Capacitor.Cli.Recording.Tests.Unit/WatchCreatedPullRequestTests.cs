using Capacitor.Cli.Core;
using Capacitor.Cli.Core.RepoEvidence;
using Capacitor.Cli.Recording.PrDetection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Recording.Tests.Unit;

public class WatchCreatedPullRequestTests {
    static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);

    static string CreatedLine(int number) =>
        $$"""{"type":"user","toolUseResult":{"stdout":"https://github.com/kurrent-io/kcap-cli/pull/{{number}}\n","gitOperation":{"pr":{"number":{{number}},"url":"https://github.com/kurrent-io/kcap-cli/pull/{{number}}","action":"created"""
      + "\"}}}}";

    static void Observe(WatchState state, string line) =>
        TranscriptRecorder.ObserveCreatedPullRequest(state, "claude", CreatedPullRequestAdapters.For("claude")!, line, new FakeTimeProvider(ReadAt));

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

    static readonly DateTimeOffset CreateStarted = new(2026, 11, 26, 12, 8, 27, 750, TimeSpan.Zero);
    static readonly DateTimeOffset CreateEnded   = CreateStarted.AddSeconds(13);
    static readonly DateTimeOffset RepliedAt     = CreateEnded.AddSeconds(7);

    // A restarted recorder reads its whole transcript again, long after it was written.
    static readonly DateTimeOffset ReadAt = RepliedAt.AddHours(1);

    static string BashCall(string command) =>
        $$$"""{"type":"assistant","timestamp":"{{{CreateStarted:O}}}","message":{"role":"assistant","content":[{"type":"tool_use","id":"toolu_1","name":"Bash","input":{"command":"{{{command}}}"}}]}}""";

    static readonly string BashResult =
        $$$"""{"type":"user","timestamp":"{{{CreateEnded:O}}}","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_1","content":"A #1070 B #1071"}]},"toolUseResult":{"stdout":"A #1070 B #1071","stderr":""}}""";

    static string Reply(params int[] numbers) =>
        $$$"""{"type":"assistant","timestamp":"{{{RepliedAt:O}}}","message":{"role":"assistant","content":[{"type":"text","text":"Opened {{{string.Join(", ", numbers.Select(n => $"[#{n}](https://github.com/kurrent-io/kcap-cli/pull/{n})"))}}}."}]}}""";

    const string HiddenCreates = "mk(){ gh pr create \\\"$@\\\" | grep -oE '[0-9]+$'; }; A=$(mk --head a); B=$(mk --head b); echo \\\"A #$A B #$B\\\"";

    static WatchState ObservedReply(string command, params int[] named) {
        var state = new WatchState();
        Observe(state, BashCall(command));
        Observe(state, BashResult);
        Observe(state, Reply(named));
        return state;
    }

    // A script that prints only the numbers leaves the reply as the one place the URLs appear.
    [Test]
    public async Task Prs_only_the_reply_names_link_as_created_in_the_session() {
        var state  = ObservedReply(HiddenCreates, 1070, 1071);
        var posted = new List<string>();

        await Link(state, DescribesCreatedAt(CreateStarted.AddSeconds(6)), (pr, createdInSession, _) => {
            posted.Add($"#{pr.PrNumber} {createdInSession}");
            return Task.FromResult(true);
        });

        await Assert.That(posted).IsEquivalentTo(["#1070 True", "#1071 True"]);
    }

    // GitHub's times are whole seconds, so a PR made in the second the command started reads as made before it.
    [Test]
    public async Task A_named_pr_created_in_the_second_the_command_started_links() {
        var state  = ObservedReply(HiddenCreates, 1070);
        var posted = 0;

        await Link(state, DescribesCreatedAt(CreateStarted.AddMilliseconds(-CreateStarted.Millisecond)), (_, _) => { posted++; return Task.FromResult(true); });

        await Assert.That(posted).IsEqualTo(1);
    }

    // A PR another session opened moments before is one gh refuses to create again, and the reply still names it.
    [Test]
    [Arguments(-30)]
    [Arguments(-600)]
    [Arguments(600)]
    public async Task A_pr_the_reply_names_that_was_created_outside_the_command_is_dropped(int secondsFromStart) {
        var state  = ObservedReply(HiddenCreates, 1070);
        var posted = 0;

        await Link(state, DescribesCreatedAt(CreateStarted.AddSeconds(secondsFromStart)), (_, _) => { posted++; return Task.FromResult(true); });

        await Assert.That(posted).IsEqualTo(0);
        await Assert.That(state.PendingCreatedPullRequests).IsEmpty();
    }

    [Test]
    public async Task A_pr_a_reply_names_without_a_create_before_it_is_not_looked_up() {
        await Assert.That(ObservedReply("gh pr list", 1070).PendingCreatedPullRequests).IsEmpty();
    }

    // Each lookup is a gh call, and a PR that failed the check once existed before any later create.
    [Test]
    public async Task A_pr_named_again_is_looked_up_once() {
        var state   = ObservedReply(HiddenCreates, 1070);
        var lookups = 0;

        for (var pass = 0; pass < 2; pass++) {
            await Link(state, (pr, _) => { lookups++; return Task.FromResult<PrInfo?>(new PrInfo(pr.Number, null, pr.Url, null, CreateStarted.AddDays(-1))); },
                (_, _) => Task.FromResult(true));
            Observe(state, Reply(1070));
        }

        await Assert.That(lookups).IsEqualTo(1);
    }

    // An example URL in a reply never resolves; a real one may only have hit a slow gh. The wait counts from when the
    // recorder read the reply, so a restart gives it afresh.
    [Test]
    [Arguments(1, true)]
    [Arguments(30, false)]
    public async Task A_named_pr_gh_cannot_describe_is_retried_only_for_a_while(int minutesAfterRead, bool kept) {
        var state = ObservedReply(HiddenCreates, 1070);

        await RecorderHousekeeping.LinkCreatedPullRequestsAsync(state, (_, _) => Task.FromResult<PrInfo?>(null), (_, _, _) => Task.FromResult(true),
            Budget, new FakeTimeProvider(ReadAt.AddMinutes(minutesAfterRead)), CancellationToken.None, lastChance: false, () => { });

        await Assert.That(state.PendingCreatedPullRequests.Count).IsEqualTo(kept ? 1 : 0);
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

        TranscriptRecorder.CreatedPullRequestsReplay(state, "split", SplitAdapter.Instance, TimeProvider.System).OnLine("call\tc1\tgh pr create --fill");
        TranscriptRecorder.ObserveCreatedPullRequest(state, "split", SplitAdapter.Instance, "result\tc1\thttps://github.com/kurrent-io/kcap-cli/pull/1917", TimeProvider.System, log.Add);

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

        TranscriptRecorder.CreatedPullRequestsReplay(state, "pi", pi, TimeProvider.System).OnLine(
            """{"type":"message","id":"a1","message":{"role":"assistant","content":[{"type":"toolCall","id":"call_pr","name":"bash","arguments":{"command":"gh pr create --fill"}}]}}""");
        TranscriptRecorder.ObserveCreatedPullRequest(state, "pi", pi,
            """{"type":"message","id":"r1","message":{"role":"toolResult","toolCallId":"call_pr","toolName":"bash","content":[{"type":"text","text":"https://github.com/kurrent-io/kcap-cli/pull/1917\n"}],"isError":false}}""", TimeProvider.System);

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
