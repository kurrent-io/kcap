using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Ide;
using Capacitor.Client;
using Capacitor.Remote.Models;
using DynamicData;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Tests.Unit.Ide;

public partial class IdeHostTests {
    const string LaunchedId = "0f8fad5bd9cb469fa16570867728950e";
    const string Viewer = "user-me";

    internal sealed class ScriptedLaunchClient : ILaunchClient {
        public ConcurrentQueue<LaunchRequest> Requests { get; } = new();
        public Func<LaunchRequest, Task<LaunchOutcome>> Handler { get; set; } =
            _ => Task.FromResult(new LaunchOutcome(true, LaunchedId, null));
        public IReadOnlySet<string>? Features { get; set; } = new HashSet<string>(StringComparer.Ordinal);

        public Task<LaunchOutcome> StartAsync(LaunchRequest request, CancellationToken ct) {
            Requests.Enqueue(request);

            return Handler(request);
        }

        public int FeatureReads;

        public Task<IReadOnlySet<string>?> GetLaunchFeaturesAsync(CancellationToken ct) {
            Interlocked.Increment(ref FeatureReads);
            return Task.FromResult(Features);
        }
    }

    internal sealed class ScriptedUploader : IAttachmentUploader {
        public ConcurrentQueue<IReadOnlyList<StagedAttachment>> Uploads { get; } = new();
        public Func<IReadOnlyList<StagedAttachment>, UploadOutcome> Handler { get; set; } =
            files => new UploadOutcome(UploadKind.Uploaded, [.. files.Select((_, i) => $"att-{i}")], null);

        public Task<UploadOutcome> UploadAsync(IReadOnlyList<StagedAttachment> files, CancellationToken ct) {
            Uploads.Enqueue(files);

            return Task.FromResult(Handler(files));
        }
    }

    static DaemonInfo Daemon(string name, string owner, string machine = "mach-there", bool connected = true) => new() {
        Name = name, OwnerUserId = owner, MachineId = machine, Connected = connected, RepoPaths = ["/w/app"],
        SupportedVendors = ["claude", "codex"], Version = "9.9.9", Platform = "linux",
    };

    static JsonObject Start(string runner, string repository = "/src/app", string vendor = "claude", bool local = true) => new() {
        ["runner"] = runner, ["local"] = local, ["repository"] = repository, ["vendor"] = vendor, ["prompt"] = "Fix the build\nthen the tests",
    };

    static async Task<JsonObject> RefusedAsync(JsonObject reply) {
        await Assert.That(reply["error"]?["code"]?.GetValue<int>()).IsEqualTo(IdeErrorCodes.StartRefused);

        return reply["error"]!["data"]!.AsObject();
    }

    [Test]
    public async Task Prepare_lists_this_machine_then_the_viewers_own_remote_daemons() {
        using var host = new Host();
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { Viewer });
        host.Daemon.StatusSubject.OnNext(new(AttachState.Connected, null, []));
        host.Daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(daemon: host.Daemon.DaemonName, supportedVendors: ["claude"]));
        host.Lane.DaemonsHandler = () => Task.FromResult<IReadOnlyList<DaemonInfo>?>([
            Daemon("box", Viewer),
            Daemon("theirs", "user-other"),
            Daemon(host.Daemon.DaemonName, Viewer, machine: MachineHere),
        ]);
        host.Launch.Features = new HashSet<string>(StringComparer.Ordinal) { ILaunchClient.BaseRefFeature };
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/prepare_start", new JsonObject()))["result"]!;
        var runners = result["runners"]!.AsArray();

        await Assert.That(runners.Select(r => r!["name"]!.GetValue<string>())).IsEquivalentTo([host.Daemon.DaemonName, "box"], CollectionOrdering.Matching);
        await Assert.That(runners[0]!["local"]!.GetValue<bool>()).IsTrue();
        await Assert.That(runners[0]!["vendors"]!.AsArray().Select(v => v!["id"]!.GetValue<string>())).IsEquivalentTo(["claude"]);
        await Assert.That(Strings(runners[1]!["repositories"])).IsEquivalentTo(["/w/app"]);
        await Assert.That(runners[1]!["vendors"]!.AsArray().Single(v => v!["id"]!.GetValue<string>() == "codex")!["codex_sandboxes"]).IsNotNull();
        await Assert.That(result["base_ref"]!.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task Prepare_lists_the_known_repositories_that_exist_on_this_machine() {
        using var dir = new TempDir();
        using var host = new Host();
        host.KnownRepositories = [dir.Path, Path.Combine(dir.Path, "gone")];
        await host.InitializeAsync();

        var runners = (await host.CallAsync("agents/prepare_start", new JsonObject()))["result"]!["runners"]!.AsArray();

        await Assert.That(Strings(runners[0]!["repositories"])).IsEquivalentTo([PlatformPaths.Normalize(dir.Path)]);
    }

    [Test]
    public async Task A_start_launches_with_what_was_asked_and_answers_with_the_agents_id() {
        using var host = new Host();
        await host.InitializeAsync();
        var parameters = Start(host.Daemon.DaemonName, vendor: "codex");
        parameters["model"] = "gpt-5";
        parameters["codex_sandbox"] = "danger-full-access";
        parameters["codex_approval"] = "never";
        parameters["visibility"] = "org";
        parameters["base_ref"] = "origin/main";
        host.Launch.Features = new HashSet<string>(StringComparer.Ordinal) { ILaunchClient.BaseRefFeature };

        var reply = await host.CallAsync("agents/start", parameters);
        host.Launch.Requests.TryDequeue(out var sent);

        await Assert.That(reply["result"]!["agent_id"]!.GetValue<string>()).IsEqualTo(LaunchedId);
        await Assert.That(sent!.DaemonName).IsEqualTo(host.Daemon.DaemonName);
        await Assert.That(sent.Model).IsEqualTo("gpt-5");
        await Assert.That(sent.CodexPosture).IsEqualTo(new CodexLaunchPosture("danger-full-access", "never"));
        await Assert.That(sent.Visibility).IsEqualTo("org");
        await Assert.That(sent.BaseRef).IsEqualTo("origin/main");
        await Assert.That(host.Directory.Placeholders.Single().Title).IsEqualTo("Fix the build");
    }

    [Test]
    public async Task A_start_on_a_daemon_the_viewer_does_not_own_is_refused_and_sends_nothing() {
        using var host = new Host();
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { Viewer });
        host.Lane.DaemonsHandler = () => Task.FromResult<IReadOnlyList<DaemonInfo>?>([Daemon("theirs", "user-other")]);
        await host.InitializeAsync();

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", Start("theirs", local: false)));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("runner_not_found");
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    [Test]
    public async Task A_start_on_the_viewers_remote_daemon_stands_in_under_the_servers_spelling() {
        using var host = new Host();
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { Viewer });
        host.Lane.DaemonsHandler = () => Task.FromResult<IReadOnlyList<DaemonInfo>?>([Daemon("box", Viewer)]);
        host.Launch.Handler = _ => Task.FromResult(new LaunchOutcome(true, "0F8FAD5B-D9CB-469F-A165-70867728950E", null));
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/start", Start("box", "/w/app", local: false));

        await Assert.That(reply["result"]!["agent_id"]!.GetValue<string>()).IsEqualTo(LaunchedId);
        await Assert.That(host.Directory.RemotePlaceholders.Single().Id).IsEqualTo("0F8FAD5B-D9CB-469F-A165-70867728950E");
        await Assert.That(host.Directory.Placeholders).IsEmpty();
    }

    [Test]
    [Arguments("launch_denied_by_owner: prompt_timeout", "denied_by_owner")]
    [Arguments("Daemon 'daemon-a' is at capacity.", "at_capacity")]
    [Arguments("invalid_base_ref: origin/nope", "missing_base_ref")]
    [Arguments("Repo path does not exist", "other")]
    public async Task A_launch_the_server_refuses_at_once_is_refused_with_its_kind(string error, string code) {
        using var host = new Host();
        host.Launch.Handler = _ => Task.FromResult(new LaunchOutcome(false, null, error));
        await host.InitializeAsync();

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", Start(host.Daemon.DaemonName)));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo(code);
        await Assert.That(refusal["reason"]!.GetValue<string>()).IsEqualTo(error);
    }

    [Test]
    public async Task A_launch_refused_for_sign_in_says_so_without_the_transport_text() {
        using var host = new Host();
        host.Launch.Handler = _ => Task.FromResult(new LaunchOutcome(false, null, "401", Unauthorized: true));
        await host.InitializeAsync();

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", Start(host.Daemon.DaemonName)));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("not_signed_in");
        await Assert.That(refusal.ContainsKey("reason")).IsFalse();
    }

    [Test]
    public async Task A_launch_that_fails_later_stays_on_the_agents_stream_as_failed() {
        using var host = new Host();
        host.Lane.LaunchFailureDetailsHandler = _ => Task.FromResult<string?>("engine log tail");
        await host.InitializeAsync();
        await host.SubscribeAgentsToEveryRootAsync("agents-1");
        await host.CallAsync("agents/start", Start(host.Daemon.DaemonName));

        host.Lane.LaunchFailuresSubject.OnNext(new LaunchFailure(LaunchedId, "Daemon 'daemon-a' is at capacity."));
        host.Time.Advance(TimeSpan.FromMilliseconds(200));
        var upserts = AgentChanges(await host.SettleAsync(), "agents-1").SelectMany(c => c["params"]!["upserts"]!.AsArray()).ToList();
        var failed = upserts.Last()!;

        await Assert.That(failed["id"]!.GetValue<string>()).IsEqualTo(LaunchedId);
        await Assert.That(failed["status"]!.GetValue<string>()).IsEqualTo("failed");
        await Assert.That(failed["attention"]!.GetValue<string>()).IsEqualTo("failed");
        await Assert.That(failed["title"]!.GetValue<string>()).IsEqualTo("Fix the build");
        await Assert.That(failed["launch_failure"]!["code"]!.GetValue<string>()).IsEqualTo("at_capacity");
        await Assert.That(failed["launch_failure"]!["details"]!.GetValue<string>()).IsEqualTo("engine log tail");
        await Assert.That(host.Directory.RemovedPlaceholders).IsEquivalentTo([LaunchedId]);
    }

    [Test]
    public async Task A_subscription_made_after_a_launch_failed_reads_it_in_the_snapshot() {
        using var host = new Host();
        await host.InitializeAsync();
        await host.CallAsync("agents/start", Start(host.Daemon.DaemonName));
        host.Lane.LaunchFailuresSubject.OnNext(new LaunchFailure(LaunchedId, "launch_denied_by_owner: default"));

        var agents = (await host.SubscribeAgentsToEveryRootAsync("agents-1"))["params"]!["agents"]!.AsArray();

        await Assert.That(agents.Single()!["launch_failure"]!["code"]!.GetValue<string>()).IsEqualTo("denied_by_owner");
    }

    [Test]
    public async Task A_failure_reported_before_the_launch_answered_still_fails_it() {
        using var host = new Host();
        host.Launch.Handler = _ => {
            host.Lane.LaunchFailuresSubject.OnNext(new LaunchFailure(LaunchedId, "invalid_base_ref: origin/nope"));

            return Task.FromResult(new LaunchOutcome(true, LaunchedId, null));
        };
        await host.InitializeAsync();
        await host.CallAsync("agents/start", Start(host.Daemon.DaemonName));

        var agents = (await host.SubscribeAgentsToEveryRootAsync("agents-1"))["params"]!["agents"]!.AsArray();

        await Assert.That(agents.Single()!["launch_failure"]!["code"]!.GetValue<string>()).IsEqualTo("missing_base_ref");
    }

    [Test]
    public async Task A_failure_for_a_launch_another_client_started_changes_nothing() {
        using var host = new Host();
        await host.InitializeAsync();

        host.Lane.LaunchFailuresSubject.OnNext(new LaunchFailure(LaunchedId, "At max capacity (4)"));
        var agents = (await host.SubscribeAgentsToEveryRootAsync("agents-1"))["params"]!["agents"]!.AsArray();

        await Assert.That(agents).IsEmpty();
        await Assert.That(host.Directory.RemovedPlaceholders).IsEmpty();
    }

    [Test]
    public async Task A_launch_is_watched_for_a_failure_only_for_an_hour() {
        const string Later = "1f8fad5bd9cb469fa16570867728950e";
        using var host = new Host();
        await host.InitializeAsync();
        await host.CallAsync("agents/start", Start(host.Daemon.DaemonName));
        host.Time.Advance(TimeSpan.FromHours(2));
        host.Launch.Handler = _ => Task.FromResult(new LaunchOutcome(true, Later, null));
        await host.CallAsync("agents/start", Start(host.Daemon.DaemonName));

        host.Lane.LaunchFailuresSubject.OnNext(new LaunchFailure(LaunchedId, "boom"));
        var agents = (await host.SubscribeAgentsToEveryRootAsync("agents-1"))["params"]!["agents"]!.AsArray();

        await Assert.That(agents).IsEmpty();
        await Assert.That(host.Directory.RemovedPlaceholders).IsEmpty();
    }

    [Test]
    public async Task A_failed_launch_keeps_what_its_stand_in_showed() {
        using var host = new Host();
        host.Launch.Handler = _ => {
            host.Directory.Rows.AddOrUpdate(AgentRow.FromPending(
                new PendingLaunchDto(LaunchedId, "claude", App, "Stand-in title", DateTime.UtcNow, Stage: "cloning"), RepoIdentity.NoRepository));

            return Task.FromResult(new LaunchOutcome(true, LaunchedId, null));
        };
        await host.InitializeAsync();
        await host.CallAsync("agents/start", Start(host.Daemon.DaemonName));
        host.Lane.LaunchFailuresSubject.OnNext(new LaunchFailure(LaunchedId, "boom"));
        host.Directory.Rows.RemoveKey($"pending:{LaunchedId}");

        var agent = (await host.SubscribeAgentsToEveryRootAsync("agents-1"))["params"]!["agents"]!.AsArray().Single()!;

        await Assert.That(agent["title"]!.GetValue<string>()).IsEqualTo("Stand-in title");
        await Assert.That(agent["status"]!.GetValue<string>()).IsEqualTo("failed");
        await Assert.That(agent.AsObject().ContainsKey("launch_stage")).IsFalse();
    }

    [Test]
    public async Task A_starts_attachments_are_uploaded_and_sent_by_id() {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "notes.md");
        await File.WriteAllTextAsync(file, "# notes");
        using var host = new Host();
        await host.InitializeAsync();
        var parameters = Start(host.Daemon.DaemonName);
        parameters["attachments"] = new JsonArray(file);

        await host.CallAsync("agents/start", parameters);
        host.Uploader.Uploads.TryDequeue(out var uploaded);
        host.Launch.Requests.TryDequeue(out var sent);

        await Assert.That(uploaded!.Single().FileName).IsEqualTo("notes.md");
        await Assert.That(uploaded!.Single().ContentType).IsEqualTo("text/plain");
        await Assert.That(sent!.AttachmentIds).IsEquivalentTo(["att-0"]);
    }

    [Test]
    public async Task An_attachment_that_cannot_be_read_refuses_the_start_and_uploads_nothing() {
        using var dir = new TempDir();
        using var host = new Host();
        await host.InitializeAsync();
        var parameters = Start(host.Daemon.DaemonName);
        parameters["attachments"] = new JsonArray(Path.Combine(dir.Path, "missing.png"));

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", parameters));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("attachment_unreadable");
        await Assert.That(host.Uploader.Uploads).IsEmpty();
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    [Test]
    public async Task A_remote_daemon_named_like_this_machines_is_neither_offered_nor_launched_on() {
        using var host = new Host();
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { Viewer });
        host.Lane.DaemonsHandler = () => Task.FromResult<IReadOnlyList<DaemonInfo>?>([Daemon(host.Daemon.DaemonName, Viewer)]);
        await host.InitializeAsync();

        var runners = (await host.CallAsync("agents/prepare_start", new JsonObject()))["result"]!["runners"]!.AsArray();
        var refusal = await RefusedAsync(await host.CallAsync("agents/start", Start(host.Daemon.DaemonName, "/w/app", local: false)));

        await Assert.That(runners.Count).IsEqualTo(1);
        await Assert.That(runners[0]!["local"]!.GetValue<bool>()).IsTrue();
        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("runner_not_found");
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    [Test]
    public async Task A_base_ref_the_server_would_drop_is_refused_before_anything_is_sent() {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "notes.md");
        await File.WriteAllTextAsync(file, "# notes");
        using var host = new Host();
        host.Launch.Features = null;
        await host.InitializeAsync();
        var parameters = Start(host.Daemon.DaemonName);
        parameters["base_ref"] = "origin/main";
        parameters["attachments"] = new JsonArray(file);

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", parameters));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("base_ref_unsupported");
        await Assert.That(host.Uploader.Uploads).IsEmpty();
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    [Test]
    public async Task Attachments_for_a_remote_daemon_too_old_to_fetch_them_are_refused() {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "notes.md");
        await File.WriteAllTextAsync(file, "# notes");
        using var host = new Host();
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { Viewer });
        host.Lane.DaemonsHandler = () => Task.FromResult<IReadOnlyList<DaemonInfo>?>([Daemon("box", Viewer) with { Version = "0.1.0" }]);
        await host.InitializeAsync();
        var parameters = Start("box", "/w/app", local: false);
        parameters["attachments"] = new JsonArray(file);

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", parameters));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("attachments_unsupported");
        await Assert.That(host.Uploader.Uploads).IsEmpty();
    }

    [Test]
    public async Task A_remote_daemon_given_away_during_the_upload_is_not_launched_on() {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "notes.md");
        await File.WriteAllTextAsync(file, "# notes");
        using var host = new Host();
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { Viewer });
        var listings = 0;
        host.Lane.DaemonsHandler = () => Task.FromResult<IReadOnlyList<DaemonInfo>?>(
            [Daemon("box", ++listings == 1 ? Viewer : "user-other")]);
        await host.InitializeAsync();
        var parameters = Start("box", "/w/app", local: false);
        parameters["attachments"] = new JsonArray(file);

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", parameters));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("runner_not_found");
        await Assert.That(host.Uploader.Uploads.Count).IsEqualTo(1);
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    [Test]
    [Arguments(UploadKind.Unauthorized, "not_signed_in")]
    [Arguments(UploadKind.Rejected, "upload_failed")]
    [Arguments(UploadKind.Unreachable, "upload_failed")]
    public async Task An_upload_that_fails_refuses_the_start_with_its_kind(UploadKind kind, string code) {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "notes.md");
        await File.WriteAllTextAsync(file, "# notes");
        using var host = new Host();
        host.Uploader.Handler = _ => new UploadOutcome(kind, [], "upload_server_failed");
        await host.InitializeAsync();
        var parameters = Start(host.Daemon.DaemonName);
        parameters["attachments"] = new JsonArray(file);

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", parameters));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo(code);
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    [Test]
    public async Task A_codex_sandbox_without_its_approval_is_invalid() {
        using var host = new Host();
        await host.InitializeAsync();
        var parameters = Start(host.Daemon.DaemonName, vendor: "codex");
        parameters["codex_sandbox"] = "read-only";

        var reply = await host.CallAsync("agents/start", parameters);

        await Assert.That(reply["error"]?["code"]?.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    [Test]
    public async Task A_lane_listing_the_agent_running_hides_the_failure_until_it_lists_it_failed() {
        using var host = new Host();
        await host.InitializeAsync();
        await host.CallAsync("agents/start", Start(host.Daemon.DaemonName));
        host.Lane.LaunchFailuresSubject.OnNext(new LaunchFailure(LaunchedId, "boom"));
        host.Directory.Rows.AddOrUpdate(Row(LaunchedId, App));

        var running = (await host.SubscribeAgentsToEveryRootAsync("agents-1"))["params"]!["agents"]!.AsArray().Single()!;
        host.Directory.Rows.AddOrUpdate(Row(LaunchedId, App) with { Status = "Failed" });
        host.Time.Advance(TimeSpan.FromMilliseconds(200));
        var failed = AgentChanges(await host.SettleAsync(), "agents-1").SelectMany(c => c["params"]!["upserts"]!.AsArray()).Last()!;

        await Assert.That(running["status"]!.GetValue<string>()).IsEqualTo("running");
        await Assert.That(running.AsObject().ContainsKey("launch_failure")).IsFalse();
        await Assert.That(failed["status"]!.GetValue<string>()).IsEqualTo("failed");
        await Assert.That(failed["launch_failure"]!["reason"]!.GetValue<string>()).IsEqualTo("boom");
    }

    [Test]
    public async Task A_remote_launch_that_fails_with_no_stand_in_left_keeps_its_runner() {
        using var host = new Host();
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { Viewer });
        host.Lane.DaemonsHandler = () => Task.FromResult<IReadOnlyList<DaemonInfo>?>([Daemon("box", Viewer)]);
        await host.InitializeAsync();
        await host.CallAsync("agents/start", Start("box", "/w/app", local: false));

        host.Lane.LaunchFailuresSubject.OnNext(new LaunchFailure(LaunchedId, "boom"));
        var agent = (await host.SubscribeAgentsToEveryRootAsync("agents-1"))["params"]!["agents"]!.AsArray().Single()!;

        await Assert.That(agent["origin"]!.GetValue<string>()).IsEqualTo("remote");
        await Assert.That(agent["daemon_name"]!.GetValue<string>()).IsEqualTo("box");
    }

    [Test]
    public async Task Prepare_finds_this_machines_accounts_by_name_when_the_listing_has_no_twin() {
        using var host = new Host();
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { Viewer });
        host.Lane.DaemonsHandler = () => Task.FromResult<IReadOnlyList<DaemonInfo>?>(
            [Daemon(host.Daemon.DaemonName, Viewer, machine: null!) with { SupportsAccountLaunches = true }]);
        host.Lane.DaemonAccountsHandler = () => Task.FromResult<IReadOnlyList<DaemonAccountsDto>?>([
            new DaemonAccountsDto {
                DaemonName = host.Daemon.DaemonName, HostId = "host-1",
                Accounts = [new ListedAccountDto { Id = "acct-1", Vendor = "claude", Directory = "/home/me/.claude", DirectoryKey = "k1", Label = "Work", RecordingState = "on" }],
            },
        ]);
        await host.InitializeAsync();

        var runners = (await host.CallAsync("agents/prepare_start", new JsonObject()))["result"]!["runners"]!.AsArray();

        await Assert.That(runners[0]!["accounts"]!.AsArray().Single()!["id"]!.GetValue<string>()).IsEqualTo("acct-1");
    }

    [Test]
    public async Task Prepare_read_across_an_account_switch_answers_with_the_next_accounts_vendor_accounts_only() {
        using var host = new Host();
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { Viewer });
        host.Lane.DaemonsHandler = () => Task.FromResult<IReadOnlyList<DaemonInfo>?>(
            [Daemon(host.Daemon.DaemonName, Viewer, machine: null!) with { SupportsAccountLaunches = true }]);
        var reads = 0;
        host.Lane.DaemonAccountsHandler = () => {
            var id = ++reads == 1 ? "acct-last" : "acct-next";
            if (reads == 1) host.Sessions.IdentitySubject.OnNext(new(1, 2, true));
            return Task.FromResult<IReadOnlyList<DaemonAccountsDto>?>([
                new DaemonAccountsDto {
                    DaemonName = host.Daemon.DaemonName, HostId = "host-1",
                    Accounts = [new ListedAccountDto { Id = id, Vendor = "claude", Directory = "/home/me/.claude", DirectoryKey = "k1", Label = "Work", RecordingState = "on" }],
                },
            ]);
        };
        await host.InitializeAsync();

        var runners = (await host.CallAsync("agents/prepare_start", new JsonObject()))["result"]!["runners"]!.AsArray();

        await Assert.That(runners[0]!["accounts"]!.AsArray().Single()!["id"]!.GetValue<string>()).IsEqualTo("acct-next");
    }

    [Test]
    public async Task Prepare_with_the_server_unreachable_lists_only_this_machine_and_no_base_ref() {
        using var host = new Host();
        host.Lane.DaemonsHandler = () => Task.FromResult<IReadOnlyList<DaemonInfo>?>(null);
        host.Lane.DaemonAccountsHandler = () => Task.FromResult<IReadOnlyList<DaemonAccountsDto>?>(null);
        host.Launch.Features = null;
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/prepare_start", new JsonObject()))["result"]!.AsObject();

        await Assert.That(result["runners"]!.AsArray().Select(r => r!["name"]!.GetValue<string>())).IsEquivalentTo([host.Daemon.DaemonName]);
        await Assert.That(result["runners"]![0]!["connected"]!.GetValue<bool>()).IsFalse();
        await Assert.That(result.ContainsKey("base_ref")).IsFalse();
    }

    [Test]
    public async Task A_launch_whose_reply_was_lost_is_refused_as_unconfirmed() {
        using var host = new Host();
        host.Launch.Handler = _ => Task.FromResult(new LaunchOutcome(false, null, "The connection was closed.", Unconfirmed: true));
        await host.InitializeAsync();

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", Start(host.Daemon.DaemonName)));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("unconfirmed");
    }

    [Test]
    public async Task A_claude_start_that_names_no_mode_starts_in_manual() {
        using var host = new Host();
        await host.InitializeAsync();

        await host.CallAsync("agents/start", Start(host.Daemon.DaemonName));
        host.Launch.Requests.TryDequeue(out var sent);

        await Assert.That(sent!.PermissionMode).IsEqualTo(ClaudePermissionModes.Manual);
    }

    [Test]
    public async Task A_remote_launchs_fallback_names_the_repository_as_its_listed_siblings_do() {
        using var host = new Host();
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { Viewer });
        host.Lane.DaemonsHandler = () => Task.FromResult<IReadOnlyList<DaemonInfo>?>([Daemon("box", Viewer)]);
        host.Directory.Rows.AddOrUpdate(Row("sibling", "/w/app") with {
            Key = "remote:sibling", Origin = AgentOrigin.Remote, DaemonName = "box", OwnerUserId = Viewer,
            RepoGroupKey = "repo:acme/app", RepoGroupLabel = "acme/app",
        });
        await host.InitializeAsync();
        await host.CallAsync("agents/start", Start("box", "/w/app", local: false));

        host.Lane.LaunchFailuresSubject.OnNext(new LaunchFailure(LaunchedId, "boom"));
        var agents = (await host.SubscribeAgentsToEveryRootAsync("agents-1"))["params"]!["agents"]!.AsArray();

        await Assert.That(agents.Single(a => a!["id"]!.GetValue<string>() == LaunchedId)!["repo_key"]!.GetValue<string>()).IsEqualTo("repo:acme/app");
    }

    [Test]
    public async Task A_blank_mode_starts_claude_in_manual() {
        using var host = new Host();
        await host.InitializeAsync();
        var parameters = Start(host.Daemon.DaemonName);
        parameters["permission_mode"] = " ";

        await host.CallAsync("agents/start", parameters);
        host.Launch.Requests.TryDequeue(out var sent);

        await Assert.That(sent!.PermissionMode).IsEqualTo(ClaudePermissionModes.Manual);
    }

    [Test]
    public async Task Another_account_signing_in_forgets_the_last_ones_failed_launches() {
        using var host = new Host();
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { Viewer });
        await host.InitializeAsync();
        await host.CallAsync("agents/start", Start(host.Daemon.DaemonName));
        host.Lane.LaunchFailuresSubject.OnNext(new LaunchFailure(LaunchedId, "boom"));

        host.Sessions.IdentitySubject.OnNext(new(0, 2, false));
        var afterSignOut = (await host.SubscribeAgentsToEveryRootAsync("agents-1"))["params"]!["agents"]!.AsArray();
        host.Sessions.IdentitySubject.OnNext(new(1, 3, true));
        var afterSwitch = (await host.SubscribeAgentsToEveryRootAsync("agents-2"))["params"]!["agents"]!.AsArray();

        await Assert.That(afterSignOut.Count).IsEqualTo(1);
        await Assert.That(afterSwitch).IsEmpty();
    }

    [Test]
    public async Task An_account_switch_during_the_upload_refuses_the_start_and_sends_nothing() {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "notes.md");
        await File.WriteAllTextAsync(file, "# notes");
        using var host = new Host();
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { Viewer });
        host.Uploader.Handler = files => {
            host.Sessions.IdentitySubject.OnNext(new(1, 2, true));
            return new UploadOutcome(UploadKind.Uploaded, ["att-0"], null);
        };
        await host.InitializeAsync();
        var parameters = Start(host.Daemon.DaemonName);
        parameters["attachments"] = new JsonArray(file);

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", parameters));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("account_changed");
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    [Test]
    public async Task Failure_details_that_arrive_while_the_next_accounts_owner_lookup_runs_are_dropped() {
        using var host = new Host();
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { Viewer });
        var details = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Lane.LaunchFailureDetailsHandler = _ => details.Task;
        await host.InitializeAsync();
        await host.CallAsync("agents/start", Start(host.Daemon.DaemonName));
        host.Lane.LaunchFailuresSubject.OnNext(new LaunchFailure(LaunchedId, "boom"));

        // As the lane does: the next account's owner lookup is still running, so no viewer ids yet.
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal));
        host.Sessions.IdentitySubject.OnNext(new(1, 2, true));
        details.SetResult("engine log tail");
        await host.Launches.DetailsRead;
        await host.SettleAsync();
        var agents = (await host.SubscribeAgentsToEveryRootAsync("agents-1"))["params"]!["agents"]!.AsArray();

        await Assert.That(agents).IsEmpty();
    }

    [Test]
    public async Task Failure_details_that_arrive_after_the_failed_launch_was_dismissed_do_not_bring_it_back() {
        using var host = new Host();
        var details = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Lane.LaunchFailureDetailsHandler = _ => details.Task;
        await host.InitializeAsync();
        await host.CallAsync("agents/start", Start(host.Daemon.DaemonName));
        host.Lane.LaunchFailuresSubject.OnNext(new LaunchFailure(LaunchedId, "boom"));

        await host.CallAsync("agents/dismiss", new JsonObject { ["agent_id"] = LaunchedId });
        details.SetResult("engine log tail");
        await host.Launches.DetailsRead;
        await host.SettleAsync();
        var agents = (await host.SubscribeAgentsToEveryRootAsync("agents-1"))["params"]!["agents"]!.AsArray();

        await Assert.That(agents).IsEmpty();
    }

    [Test]
    public async Task Another_account_signing_in_takes_down_the_last_ones_launch_stand_ins() {
        using var host = new Host();
        await host.InitializeAsync();
        await host.CallAsync("agents/start", Start(host.Daemon.DaemonName));

        host.Sessions.IdentitySubject.OnNext(new(1, 2, true));

        await Assert.That(host.Directory.RemovedPlaceholders).Contains(LaunchedId);
    }

    [Test]
    public async Task An_account_switch_before_the_upload_refuses_the_start_and_uploads_nothing() {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "notes.md");
        await File.WriteAllTextAsync(file, "# notes");
        using var host = new Host();
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { Viewer });
        host.Lane.DaemonsHandler = () => {
            host.Sessions.IdentitySubject.OnNext(new(1, 2, true));
            return Task.FromResult<IReadOnlyList<DaemonInfo>?>([Daemon("box", Viewer)]);
        };
        await host.InitializeAsync();
        var parameters = Start("box", "/w/app", local: false);
        parameters["attachments"] = new JsonArray(file);

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", parameters));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("account_changed");
        await Assert.That(host.Uploader.Uploads).IsEmpty();
    }

    [Test]
    public async Task A_start_without_a_runner_repository_or_vendor_is_invalid() {
        using var host = new Host();
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/start", new JsonObject { ["runner"] = host.Daemon.DaemonName });

        await Assert.That(reply["error"]?["code"]?.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
    }
}
