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

        public Task<NextWorkRead<NextWorkSnapshotDto>> SnapshotAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> DismissAsync(string targetKey, string? repoHash, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> CloseLooseEndAsync(string looseEndId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> DeferLooseEndAsync(string looseEndId, DateTimeOffset until, CancellationToken ct) => throw new NotSupportedException();
        public Task<NextWorkRead<NextWorkLaunchResultDto>> LaunchAsync(NextWorkLaunchRequestDto request, CancellationToken ct) => throw new NotSupportedException();
        public string? Resolve(string pathOrUrl) => null;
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
}
