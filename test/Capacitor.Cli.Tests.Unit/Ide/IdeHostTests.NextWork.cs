using TUnit.Assertions.Enums;
using System.Globalization;
using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Capacitor.Cli.Ide;
using Capacitor.Client;
using Capacitor.Remote.Models;

namespace Capacitor.Cli.Tests.Unit.Ide;

public partial class IdeHostTests {
    const string ItemKey = "wi:item-1";

    internal sealed class ScriptedNextWork : INextWorkApi {
        public ConcurrentQueue<string> Prepared { get; } = new();

        public NextWorkRead<NextWorkLaunchPreparationDto> Preparation { get; set; } = new(NextWorkReadKind.Ready,
            new NextWorkLaunchPreparationDto(null, "kurrent-io/app", [new("daemon-a", "/src/app", ["claude", "codex"], "user-me")], [], "Do the item"));

        public Func<NextWorkRead<NextWorkLaunchPreparationDto>, NextWorkRead<NextWorkLaunchPreparationDto>>? Answer { get; set; }

        public Task<NextWorkRead<NextWorkLaunchPreparationDto>> PrepareLaunchAsync(string targetKey, CancellationToken ct) {
            Prepared.Enqueue(targetKey);
            return Task.FromResult(Answer is { } answer ? answer(Preparation) : Preparation);
        }

        public NextWorkRead<NextWorkSnapshotDto> Snapshot { get; set; } = new(NextWorkReadKind.Ready, new NextWorkSnapshotDto(
            DateTimeOffset.Parse("2026-12-14T09:30:00Z", CultureInfo.InvariantCulture), false, true,
            new Dictionary<string, string> { ["a1b2c3"] = "kurrent-io/app" }, [
                new("wi:item-1", "work_item", "item-1", "Fix the flaky test", "/work/item-1", "a1b2c3", "tracker", 1, 1,
                    "You were last on it", new(2, 2, true, 3, 1.5), [new("session", "kcap", "Stopped halfway through", SessionId: "sess-ended")],
                    TrackerDependent: true),
                new("le:loose-1", "loose_end", "loose-1", "Remove the old flag", null, "unnamed", null, 2, null, null, null, null),
            ]));

        public Func<NextWorkRead<NextWorkSnapshotDto>, NextWorkRead<NextWorkSnapshotDto>>? Snapshotted { get; set; }

        public Task<NextWorkRead<NextWorkSnapshotDto>> SnapshotAsync(CancellationToken ct) =>
            Task.FromResult(Snapshotted is { } snapshotted ? snapshotted(Snapshot) : Snapshot);
        public Task<bool> DismissAsync(string targetKey, string? repoHash, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> CloseLooseEndAsync(string looseEndId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> DeferLooseEndAsync(string looseEndId, DateTimeOffset until, CancellationToken ct) => throw new NotSupportedException();
        public Task<NextWorkRead<NextWorkLaunchResultDto>> LaunchAsync(NextWorkLaunchRequestDto request, CancellationToken ct) => throw new NotSupportedException();
        /// <summary>Runs as each link is made absolute, part-way through building a list.</summary>
        public Action? OnResolve { get; set; }

        public string? Resolve(string pathOrUrl) {
            OnResolve?.Invoke();
            return "https://kcap.example.com" + pathOrUrl;
        }
    }

    static async Task<JsonNode> PrepareNextWorkAsync(Host host, string key = ItemKey) =>
        (await host.CallAsync("agents/prepare_next_work", new JsonObject { ["target_key"] = key }))["result"]!;

    static JsonObject StartNextWork(Host host, string key = ItemKey) {
        var parameters = Start(host.Daemon.DaemonName);
        parameters["next_work"] = new JsonObject { ["target_key"] = key };
        return parameters;
    }

    [Test]
    public async Task Prepare_next_work_offers_the_servers_checkouts_and_prompt() {
        using var dir = new TempDir();
        using var host = new Host();
        host.KnownRepositories = [dir.Path];
        host.NextWork.Preparation = new(NextWorkReadKind.Ready, new NextWorkLaunchPreparationDto(null, "kurrent-io/app", [
            new(host.Daemon.DaemonName, dir.Path, ["claude"], Viewer),
            new("box", "/w/app", ["codex"], Viewer),
        ], [], "Do the item"));
        await host.InitializeAsync();

        var result = await PrepareNextWorkAsync(host);
        var checkouts = result["checkouts"]!.AsArray();

        await Assert.That(host.NextWork.Prepared).IsEquivalentTo([ItemKey]);
        await Assert.That(result["refusal"]).IsNull();
        await Assert.That(result["repository"]!.GetValue<string>()).IsEqualTo("kurrent-io/app");
        await Assert.That(result["prompt"]!.GetValue<string>()).IsEqualTo("Do the item");
        await Assert.That(checkouts[0]!["local"]!.GetValue<bool>()).IsTrue();
        await Assert.That(checkouts[1]!["runner"]!.GetValue<string>()).IsEqualTo("box");
        await Assert.That(checkouts[1]!["local"]!.GetValue<bool>()).IsFalse();
        await Assert.That(Strings(checkouts[1]!["vendors"])).IsEquivalentTo(["codex"]);
    }

    [Test]
    public async Task Prepare_next_work_drops_a_checkout_on_a_remote_daemon_named_like_this_one() {
        using var dir = new TempDir();
        using var host = new Host();
        host.KnownRepositories = [dir.Path];
        host.NextWork.Preparation = new(NextWorkReadKind.Ready, new NextWorkLaunchPreparationDto(null, "kurrent-io/app", [
            new(host.Daemon.DaemonName, dir.Path, ["claude"], Viewer),
            new(host.Daemon.DaemonName, "/elsewhere/app", ["claude"], Viewer),
        ], [], "Do the item"));
        await host.InitializeAsync();

        var checkouts = (await PrepareNextWorkAsync(host))["checkouts"]!.AsArray();

        await Assert.That(checkouts.Count).IsEqualTo(1);
        await Assert.That(checkouts[0]!["repository"]!.GetValue<string>()).IsEqualTo(dir.Path);
        await Assert.That(checkouts[0]!["local"]!.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task Prepare_next_work_passes_on_the_servers_refusal_with_what_it_still_gives() {
        using var host = new Host();
        host.NextWork.Preparation = new(NextWorkReadKind.Ready, new NextWorkLaunchPreparationDto("no_matching_daemon", "kurrent-io/app", [], [], "Do the item"));
        await host.InitializeAsync();

        var result = await PrepareNextWorkAsync(host);

        await Assert.That(result["refusal"]!.GetValue<string>()).IsEqualTo("no_matching_daemon");
        await Assert.That(result["prompt"]!.GetValue<string>()).IsEqualTo("Do the item");
        await Assert.That(result["checkouts"]!.AsArray()).IsEmpty();
    }

    [Test]
    public async Task With_no_matching_daemon_prepare_next_work_names_this_machines_checkout() {
        using var other = new TempDir();
        using var dir = new TempDir();
        using var host = new Host();
        host.KnownRepositories = [other.Path, dir.Path];
        host.Origins[other.Path] = "git@github.com:kurrent-io/other.git";
        host.Origins[dir.Path] = "https://github.com/kurrent-io/app.git";
        host.NextWork.Preparation = new(NextWorkReadKind.Ready, new NextWorkLaunchPreparationDto("no_matching_daemon", "kurrent-io/app", [], [], "Do the item"));
        await host.InitializeAsync();

        var result = await PrepareNextWorkAsync(host);

        await Assert.That(result["local_checkout"]!.GetValue<string>()).IsEqualTo(dir.Path);
    }

    [Test]
    public async Task A_checkout_whose_origin_changed_is_not_named_for_its_old_repository() {
        using var dir = new TempDir();
        using var host = new Host();
        host.KnownRepositories = [dir.Path];
        host.Origins[dir.Path] = "https://github.com/kurrent-io/app.git";
        host.NextWork.Preparation = new(NextWorkReadKind.Ready, new NextWorkLaunchPreparationDto("no_matching_daemon", "kurrent-io/app", [], [], "Do the item"));
        await host.InitializeAsync();
        await PrepareNextWorkAsync(host);
        host.Origins[dir.Path] = "https://github.com/kurrent-io/other.git";

        var result = await PrepareNextWorkAsync(host);

        await Assert.That(result["local_checkout"]).IsNull();
    }

    [Test]
    public async Task Prepare_next_work_names_no_local_checkout_when_the_server_found_one() {
        using var dir = new TempDir();
        using var host = new Host();
        host.KnownRepositories = [dir.Path];
        host.Origins[dir.Path] = "https://github.com/kurrent-io/app.git";
        await host.InitializeAsync();

        var result = await PrepareNextWorkAsync(host);

        await Assert.That(result["local_checkout"]).IsNull();
    }

    [Test]
    [Arguments(NextWorkReadKind.Unavailable, "unavailable")]
    [Arguments(NextWorkReadKind.SignedOut, "not_signed_in")]
    [Arguments(NextWorkReadKind.Failed, "unknown")]
    public async Task Prepare_next_work_says_why_the_server_gave_nothing(NextWorkReadKind kind, string refusal) {
        using var host = new Host();
        host.NextWork.Preparation = new(kind);
        await host.InitializeAsync();

        var result = await PrepareNextWorkAsync(host);

        await Assert.That(result["refusal"]!.GetValue<string>()).IsEqualTo(refusal);
    }

    [Test]
    public async Task Prepare_next_work_read_across_an_account_switch_answers_for_the_next_account() {
        using var host = new Host();
        var reads = 0;
        host.NextWork.Answer = preparation => {
            if (++reads > 1) return preparation;
            host.Sessions.IdentitySubject.OnNext(new(1, 2, true));
            return new(NextWorkReadKind.Ready, new NextWorkLaunchPreparationDto("target_not_visible", null, [], [], null));
        };
        await host.InitializeAsync();

        var result = await PrepareNextWorkAsync(host);

        await Assert.That(reads).IsEqualTo(2);
        await Assert.That(result["refusal"]).IsNull();
        await Assert.That(result["prompt"]!.GetValue<string>()).IsEqualTo("Do the item");
    }

    [Test]
    public async Task Prepare_next_work_listing_this_machines_repositories_across_an_account_switch_reads_again() {
        using var host = new Host();
        var reads = 0;
        var listings = 0;
        host.NextWork.Answer = preparation => { reads++; return preparation; };
        host.OnListRepositories = () => {
            if (++listings == 1) host.Sessions.IdentitySubject.OnNext(new(1, 2, true));
        };
        await host.InitializeAsync();

        await PrepareNextWorkAsync(host);

        await Assert.That(reads).IsEqualTo(2);
    }

    [Test]
    public async Task Prepare_next_work_refuses_a_target_no_launch_claims_without_asking_the_server() {
        using var host = new Host();
        await host.InitializeAsync();

        var result = await PrepareNextWorkAsync(host, "pr:kurrent-io/app#7");

        await Assert.That(result["refusal"]!.GetValue<string>()).IsEqualTo("target_not_launchable");
        await Assert.That(host.NextWork.Prepared).IsEmpty();
    }

    [Test]
    public async Task A_next_work_start_carries_its_target_beside_an_ordinary_start() {
        using var host = new Host();
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/start", StartNextWork(host));
        host.Launch.Requests.TryDequeue(out var sent);

        await Assert.That(reply["result"]!["agent_id"]!.GetValue<string>()).IsEqualTo(LaunchedId);
        await Assert.That(sent!.NextWorkTargetKey).IsEqualTo(ItemKey);
        await Assert.That(sent.RepoPath).IsEqualTo("/src/app");
        await Assert.That(sent.Prompt).IsEqualTo("Fix the build\nthen the tests");
    }

    [Test]
    public async Task A_next_work_start_the_server_will_not_claim_is_refused_with_the_claims_code() {
        using var host = new Host();
        host.Launch.Handler = _ => Task.FromResult(new LaunchOutcome(false, null,
            "An unexpected error occurred invoking 'RequestLaunchAgentV2' on the server. HubException: already_in_progress: This work is already reserved or in progress."));
        await host.InitializeAsync();

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", StartNextWork(host)));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("already_in_progress");
        await Assert.That(refusal["reason"]!.GetValue<string>()).IsEqualTo("This work is already reserved or in progress.");
    }

    [Test]
    public async Task A_next_work_start_for_a_target_no_launch_claims_is_refused_and_sends_nothing() {
        using var host = new Host();
        await host.InitializeAsync();

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", StartNextWork(host, "pr:kurrent-io/app#7")));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("target_not_launchable");
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    [Test]
    public async Task A_start_that_resumes_and_starts_next_work_is_invalid() {
        using var host = new Host();
        await host.InitializeAsync();
        var parameters = Resume();
        parameters["next_work"] = new JsonObject { ["target_key"] = ItemKey };

        var reply = await host.CallAsync("agents/start", parameters);

        await Assert.That(reply["error"]!["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    static async Task<JsonNode> ListNextWorkAsync(Host host) => (await host.CallAsync("next_work/list", null))["result"]!;

    [Test]
    public async Task Next_work_lists_the_servers_items_in_its_order_with_their_repositories_and_links() {
        using var host = new Host();
        await host.InitializeAsync();

        var result = await ListNextWorkAsync(host);
        var items = result["items"]!.AsArray();

        await Assert.That(result["refusal"]).IsNull();
        await Assert.That(result["incomplete"]!.GetValue<bool>()).IsTrue();
        await Assert.That(items.Select(item => item!["target_key"]!.GetValue<string>())).IsEquivalentTo(["wi:item-1", "le:loose-1"], CollectionOrdering.Matching);
        await Assert.That(items[0]!["repository"]!.GetValue<string>()).IsEqualTo("kurrent-io/app");
        await Assert.That(items[0]!["href"]!.GetValue<string>()).IsEqualTo("https://kcap.example.com/work/item-1");
        await Assert.That(items[0]!["facets"]!["others_waiting"]!.GetValue<int>()).IsEqualTo(2);
        await Assert.That(items[0]!["evidence"]![0]!["session_id"]!.GetValue<string>()).IsEqualTo("sess-ended");
        await Assert.That(items[1]!["repository"]).IsNull();
        await Assert.That(items[1]!["repo_hash"]!.GetValue<string>()).IsEqualTo("unnamed");
    }

    [Test]
    [Arguments(NextWorkReadKind.Unavailable, "unavailable")]
    [Arguments(NextWorkReadKind.SignedOut, "not_signed_in")]
    [Arguments(NextWorkReadKind.Failed, "unknown")]
    public async Task Next_work_says_why_the_server_gave_none(NextWorkReadKind kind, string refusal) {
        using var host = new Host();
        host.NextWork.Snapshot = new(kind);
        await host.InitializeAsync();

        var result = await ListNextWorkAsync(host);

        await Assert.That(result["refusal"]!.GetValue<string>()).IsEqualTo(refusal);
        await Assert.That(result["items"]!.AsArray()).IsEmpty();
        await Assert.That((result["partial"]!.GetValue<bool>(), result["incomplete"]!.GetValue<bool>())).IsEqualTo((false, false));
    }

    /// <summary>An item without a key cannot be prepared or started, so it is left out, as the desktop leaves it out.</summary>
    [Test]
    public async Task Next_work_leaves_out_an_item_with_no_key() {
        using var host = new Host();
        host.NextWork.Snapshotted = snapshot => new(NextWorkReadKind.Ready, snapshot.Value! with {
            Candidates = [new(" ", "work_item", null, "No key", null, null, null, 1, null, null, null, null), .. snapshot.Value!.Candidates!],
        });
        await host.InitializeAsync();

        var result = await ListNextWorkAsync(host);

        await Assert.That(result["items"]!.AsArray().Select(item => item!["target_key"]?.GetValue<string>() ?? "(none)"))
            .IsEquivalentTo(["wi:item-1", "le:loose-1"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Next_work_read_across_an_account_switch_answers_for_the_next_account() {
        using var host = new Host();
        var reads = 0;
        host.NextWork.Snapshotted = snapshot => {
            if (++reads > 1) return snapshot;
            host.Sessions.IdentitySubject.OnNext(new(1, 2, true));
            return new(NextWorkReadKind.Ready, new NextWorkSnapshotDto(null, false, false, null, []));
        };
        await host.InitializeAsync();

        var result = await ListNextWorkAsync(host);

        await Assert.That(reads).IsEqualTo(2);
        await Assert.That(result["items"]!.AsArray().Count).IsEqualTo(2);
    }

    [Test]
    public async Task Next_work_read_across_a_sign_out_is_not_answered() {
        using var host = new Host();
        host.NextWork.Snapshotted = snapshot => {
            host.Lane.StatusSubject.OnNext(new(ServerLaneState.SignedOut));
            return snapshot;
        };
        await host.InitializeAsync();

        var result = await ListNextWorkAsync(host);

        await Assert.That(result["refusal"]!.GetValue<string>()).IsEqualTo("not_signed_in");
        await Assert.That(result["items"]!.AsArray()).IsEmpty();
    }

    /// <summary>A list built for the last viewer must not reach the client after it has been told that viewer signed out.</summary>
    [Test]
    public async Task A_list_still_being_built_when_the_viewer_signs_out_is_not_sent() {
        using var host = new Host();
        await host.InitializeAsync();
        using var resolving = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        host.NextWork.OnResolve = () => {
            resolving.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };

        host.Input.Send("""{"jsonrpc":"2.0","id":900,"method":"next_work/list"}""");
        await Task.Run(() => resolving.Wait(TimeSpan.FromSeconds(30)));
        host.NextWork.OnResolve = null;
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.SignedOut));
        await host.UntilAsync(m => m["method"]?.GetValue<string>() == "connection/changed", "connection/changed for the sign-out");
        release.Set();
        var reply = await host.UntilAsync(m => m["id"]?.GetValue<int>() == 900, "the reply to next_work/list");

        await Assert.That(reply["result"]!["refusal"]!.GetValue<string>()).IsEqualTo("not_signed_in");
        await Assert.That(reply["result"]!["items"]!.AsArray()).IsEmpty();
    }

    /// <summary>Next work is the viewer's own, so a list built before another account signed in is built again, after the
    /// client is told of that account.</summary>
    [Test]
    public async Task A_list_still_being_built_when_another_account_signs_in_follows_the_news_of_it() {
        using var host = new Host();
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Subject: "user-a"));
        await host.InitializeAsync();
        using var resolving = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var reads = 0;
        host.NextWork.OnResolve = () => {
            if (Interlocked.Increment(ref reads) > 1) return;

            resolving.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };

        host.Input.Send("""{"jsonrpc":"2.0","id":902,"method":"next_work/list"}""");
        await Task.Run(() => resolving.Wait(TimeSpan.FromSeconds(30)));
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Subject: "user-b"));
        release.Set();
        var first = await host.UntilAsync(
            m => m["params"]?["server"]?["user_id"]?.GetValue<string>() == "user-b" || m["id"]?.GetValue<int>() == 902,
            "connection/changed for user-b or the reply");

        await Assert.That(first["method"]?.GetValue<string>()).IsEqualTo("connection/changed");
        await host.UntilAsync(m => m["id"]?.GetValue<int>() == 902, "the reply to next_work/list");
        await Assert.That(Volatile.Read(ref reads)).IsEqualTo(2);
    }

    /// <summary>A connection that changes and comes back to what it was while a list is built may have read for another
    /// account in between, so the list is built again.</summary>
    [Test]
    public async Task A_list_built_while_the_connection_changes_and_changes_back_is_built_again() {
        using var host = new Host();
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Subject: "user-a"));
        await host.InitializeAsync();
        using var resolving = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var reads = 0;
        host.NextWork.OnResolve = () => {
            if (Interlocked.Increment(ref reads) > 1) return;

            resolving.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };

        host.Input.Send("""{"jsonrpc":"2.0","id":903,"method":"next_work/list"}""");
        await Task.Run(() => resolving.Wait(TimeSpan.FromSeconds(30)));
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Subject: "user-b"));
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Subject: "user-a"));
        await host.UntilAsync(m => m["params"]?["server"]?["user_id"]?.GetValue<string>() == "user-a", "connection/changed back to user-a");
        release.Set();
        await host.UntilAsync(m => m["id"]?.GetValue<int>() == 903, "the reply to next_work/list");

        await Assert.That(Volatile.Read(ref reads)).IsEqualTo(2);
    }

    /// <summary>A list is read for the connection the client has been told of, so one asked for while the news of another
    /// is still queued follows that news.</summary>
    [Test]
    public async Task A_list_asked_for_while_a_connection_change_is_queued_follows_it() {
        using var host = new Host();
        await host.InitializeAsync();
        using var hold = new ManualResetEventSlim();
        host.Ide.Outbox.Send("test/hold", new JsonObject(), stillWanted: () => {
            hold.Wait(TimeSpan.FromSeconds(30));
            return false;
        });

        host.Lane.StatusSubject.OnNext(new(ServerLaneState.SignedOut));
        host.Input.Send("""{"jsonrpc":"2.0","id":901,"method":"next_work/list"}""");
        await Task.Delay(200);
        hold.Set();
        var first = await host.UntilAsync(m => m["method"]?.GetValue<string>() == "connection/changed" || m["id"]?.GetValue<int>() == 901,
            "connection/changed or the reply");

        await Assert.That(first["method"]?.GetValue<string>()).IsEqualTo("connection/changed");
        var reply = await host.UntilAsync(m => m["id"]?.GetValue<int>() == 901, "the reply to next_work/list");
        await Assert.That(reply["result"]!["refusal"]!.GetValue<string>()).IsEqualTo("not_signed_in");
    }

    /// <summary>Only work items and loose ends can be prepared and started, so the list offers nothing else.</summary>
    [Test]
    public async Task Next_work_lists_only_what_can_be_started_in_the_servers_order() {
        using var host = new Host();
        host.NextWork.Snapshotted = snapshot => new(NextWorkReadKind.Ready, snapshot.Value! with {
            Candidates = [
                new("pr:kurrent-io/app#7", "pull_request", "7", "A pull request", null, null, null, 1, null, null, null, null),
                snapshot.Value!.Candidates![0],
                new("session:sess-1", "session", "sess-1", "A session", null, null, null, 1, null, null, null, null),
                snapshot.Value!.Candidates![1],
            ],
        });
        await host.InitializeAsync();

        var result = await ListNextWorkAsync(host);

        await Assert.That(result["items"]!.AsArray().Select(item => item!["target_key"]!.GetValue<string>()))
            .IsEquivalentTo(["wi:item-1", "le:loose-1"], CollectionOrdering.Matching);
    }
}
