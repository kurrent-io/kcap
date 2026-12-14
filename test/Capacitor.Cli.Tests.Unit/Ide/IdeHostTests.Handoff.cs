using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Handoff;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Ide;
using Capacitor.Client;
using Capacitor.Remote.Models;
using DynamicData;

namespace Capacitor.Cli.Tests.Unit.Ide;

public partial class IdeHostTests {
    const string AppOrigin = "https://github.com/kurrent-io/app.git";

    static HandoffLaunchStart HandedOff(string sha = "abc1234def") => new(
        "", sha, nameof(HandoffCheckout.CheckoutBranch), "feature", sha, nameof(HandoffSource.Branch), nameof(HandoffDetachReason.None),
        null, false, null, null);

    /// <summary>A host where everything a hand-off needs is in place: the server and the daemon both carry it, the daemon
    /// probes offline and is signed in to the same server, the session names a repository and this machine has a
    /// checkout of it.</summary>
    static Host Handoffable(RepoSessionDto? session = null) {
        var host = new Host();
        host.Sessions.EndedCache.AddOrUpdate(session ?? Ended());
        host.Launch.Features = new HashSet<string>(StringComparer.Ordinal) { HandoffWire.Capability };
        host.Daemon.StatusSubject.OnNext(new(AttachState.Connected, null, [HandoffWire.Capability, HandoffWire.LocalProbeCapability]));
        host.Daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(daemon: host.Daemon.DaemonName, serverUrl: ServerUrl, supportedVendors: ["claude"]));
        host.Sessions.HandoffContext = new(EndedId, "kurrent-io", "app", "feature", null, ["c1", "c2"]);
        host.Sessions.Summary = new() { SessionId = EndedId, Status = "ended", StartedAt = DateTimeOffset.UnixEpoch, Model = "claude-opus-5", Effort = "high", PermissionMode = "acceptEdits" };
        host.Origins[App] = AppOrigin;
        host.ProbeHandoff = request => Task.FromResult<HandoffProbeReplyDto?>(
            new(null, null, HandedOff(), nameof(HandoffCompleteness.PartlyMissing), ["c2"]));
        return host;
    }

    static async Task<JsonNode> PrepareHandoffAsync(Host host, string sessionId = EndedId) =>
        (await host.CallAsync("agents/prepare_handoff", new JsonObject { ["session_id"] = sessionId }))["result"]!;

    static JsonObject Handoff(string? repository = null, string sessionId = EndedId) => new() {
        ["handoff"] = new JsonObject { ["session_id"] = sessionId }, ["repository"] = repository ?? App, ["vendor"] = "claude",
        ["prompt"] = "Pick this up",
    };

    [Test]
    public async Task Prepare_handoff_offers_this_machines_checkouts_and_where_the_new_session_would_start() {
        using var sibling = new TempDir();
        using var host = Handoffable();
        host.KnownRepositories = [sibling.Path];
        host.Origins[sibling.Path] = AppOrigin;
        List<HandoffProbeRequestDto> probed = [];
        host.ProbeHandoff = request => {
            probed.Add(request);
            return Task.FromResult<HandoffProbeReplyDto?>(new(null, null, HandedOff(), nameof(HandoffCompleteness.PartlyMissing), ["c2"]));
        };
        await host.InitializeAsync();

        var result = await PrepareHandoffAsync(host);
        var start = result["start"]!;

        await Assert.That(result["refusal"]).IsNull();
        await Assert.That(result["repository"]!.GetValue<string>()).IsEqualTo("kurrent-io/app");
        await Assert.That(Strings(result["checkouts"])).IsEquivalentTo([App, sibling.Path]);
        await Assert.That(start["checkout"]!.GetValue<string>()).IsEqualTo(App);
        await Assert.That(start["needs_origin"]!.GetValue<bool>()).IsFalse();
        await Assert.That(start["branch"]!.GetValue<string>()).IsEqualTo("feature");
        await Assert.That(start["placement"]!.GetValue<string>()).IsEqualTo("checkout_branch");
        await Assert.That(start["detach_reason"]).IsNull();
        await Assert.That(start["completeness"]!.GetValue<string>()).IsEqualTo("partly_missing");
        await Assert.That(start["missing_commits"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(probed.Single()).IsEqualTo(probed[0] with { RepoPath = App, RepoOwner = "kurrent-io", RepoName = "app", Branch = "feature", LocalOnly = true });
    }

    [Test]
    public async Task Prepare_handoff_offers_the_sessions_own_choices_where_this_machine_still_has_them() {
        using var host = Handoffable();
        await host.InitializeAsync();

        var defaults = (await PrepareHandoffAsync(host))["defaults"]!;

        await Assert.That(defaults["vendor"]!.GetValue<string>()).IsEqualTo("claude");
        await Assert.That(defaults["model"]!.GetValue<string>()).IsEqualTo("claude-opus-5");
        await Assert.That(defaults["effort"]!.GetValue<string>()).IsEqualTo("high");
        await Assert.That(defaults["permission_mode"]!.GetValue<string>()).IsEqualTo("acceptEdits");
    }

    [Test]
    public async Task Prepare_handoff_drops_a_choice_this_machine_does_not_offer() {
        using var host = Handoffable();
        host.Sessions.Summary = new() { SessionId = EndedId, Status = "ended", StartedAt = DateTimeOffset.UnixEpoch, Model = "retired-model", Effort = "ludicrous", PermissionMode = "dontAsk" };
        await host.InitializeAsync();

        var defaults = (await PrepareHandoffAsync(host))["defaults"]!;

        await Assert.That(defaults["vendor"]!.GetValue<string>()).IsEqualTo("claude");
        await Assert.That(defaults["model"]).IsNull();
        await Assert.That(defaults["effort"]).IsNull();
        await Assert.That(defaults["permission_mode"]).IsNull();
    }

    [Test]
    public async Task Prepare_handoff_offers_an_effort_only_where_the_sessions_model_takes_it() {
        using var host = Handoffable();
        host.Daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(
            daemon: host.Daemon.DaemonName, serverUrl: ServerUrl, supportedVendors: ["claude"],
            vendorModels: new() { ["claude"] = [new("claude-opus-5", "Claude Opus 5", ["low", "medium"])] }));
        await host.InitializeAsync();

        var defaults = (await PrepareHandoffAsync(host))["defaults"]!;

        await Assert.That(defaults["model"]!.GetValue<string>()).IsEqualTo("claude-opus-5");
        await Assert.That(defaults["effort"]).IsNull();
    }

    [Test]
    public async Task Prepare_handoff_leaves_the_start_to_origin_where_the_daemon_cannot_probe_offline() {
        using var host = Handoffable();
        host.Daemon.StatusSubject.OnNext(new(AttachState.Connected, null, [HandoffWire.Capability]));
        var probes = 0;
        host.ProbeHandoff = _ => { probes++; return Task.FromResult<HandoffProbeReplyDto?>(null); };
        await host.InitializeAsync();

        var start = (await PrepareHandoffAsync(host))["start"]!;

        await Assert.That(probes).IsEqualTo(0);
        await Assert.That(start["checkout"]!.GetValue<string>()).IsEqualTo(App);
        await Assert.That(start["needs_origin"]!.GetValue<bool>()).IsTrue();
    }

    [Test]
    [Arguments("session_not_found")]
    [Arguments("signed_out")]
    [Arguments("not_ended")]
    [Arguments("server_unsupported")]
    [Arguments("daemon_not_running")]
    [Arguments("daemon_unsupported")]
    [Arguments("daemon_on_another_server")]
    [Arguments("no_vendor")]
    [Arguments("not_signed_in")]
    [Arguments("unknown")]
    [Arguments("no_repository")]
    [Arguments("no_remote")]
    [Arguments("no_checkout")]
    [Arguments("not_allowed")]
    [Arguments("checkout_unreadable")]
    public async Task Prepare_handoff_says_why_a_session_cannot_be_handed_off(string refusal) {
        using var host = Handoffable(refusal == "not_ended" ? Ended(status: "active") : null);
        switch (refusal) {
            case "session_not_found": host.Sessions.EndedCache.Clear(); break;
            case "signed_out": host.Lane.StatusSubject.OnNext(new(ServerLaneState.SignedOut)); break;
            case "no_vendor":
                host.Daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(daemon: host.Daemon.DaemonName, serverUrl: ServerUrl, supportedVendors: []));
                break;
            case "server_unsupported": host.Launch.Features = new HashSet<string>(StringComparer.Ordinal); break;
            case "daemon_not_running": host.Daemon.StatusSubject.OnNext(new(AttachState.Unreachable, "down", null)); break;
            case "daemon_unsupported": host.Daemon.StatusSubject.OnNext(new(AttachState.Connected, null, [])); break;
            case "daemon_on_another_server":
                host.Daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(daemon: host.Daemon.DaemonName, serverUrl: "https://elsewhere.example", supportedVendors: ["claude"]));
                break;
            case "not_signed_in": host.Sessions.HandoffContextOutcome = ServerReadOutcome.Unauthorized; break;
            case "unknown": host.Sessions.HandoffContextOutcome = ServerReadOutcome.Failed; break;
            case "no_repository": host.Sessions.HandoffContext = new(EndedId, null, null, "feature", null, null); break;
            case "no_remote": host.Sessions.HandoffContext = new(EndedId, "local~abc", "app", "feature", null, null); break;
            case "no_checkout": host.Origins.Clear(); break;
            case "not_allowed":
                host.ProbeHandoff = _ => Task.FromResult<HandoffProbeReplyDto?>(new(HandoffRefusals.RepoNotAllowed, null, null, null, null));
                break;
            case "checkout_unreadable":
                host.ProbeHandoff = _ => Task.FromResult<HandoffProbeReplyDto?>(new(null, "fatal: bad object", null, null, null));
                break;
        }
        await host.InitializeAsync();

        var result = await PrepareHandoffAsync(host);

        await Assert.That(result["refusal"]!.GetValue<string>()).IsEqualTo(refusal == "signed_out" ? "not_signed_in" : refusal);
        await Assert.That(result["start"]).IsNull();
    }

    [Test]
    public async Task Prepare_handoff_read_across_an_account_switch_answers_for_the_next_account() {
        using var host = Handoffable();
        var probes = 0;
        host.ProbeHandoff = _ => {
            if (++probes == 1) host.Sessions.IdentitySubject.OnNext(new(1, 2, true));
            return Task.FromResult<HandoffProbeReplyDto?>(new(null, null, HandedOff(), null, null));
        };
        await host.InitializeAsync();

        await PrepareHandoffAsync(host);

        await Assert.That(probes).IsEqualTo(2);
    }

    [Test]
    public async Task A_handoff_start_reads_where_it_starts_from_origin_and_launches_it_here() {
        using var host = Handoffable();
        List<HandoffProbeRequestDto> probed = [];
        host.ProbeHandoff = request => {
            probed.Add(request);
            return Task.FromResult<HandoffProbeReplyDto?>(new(null, null, HandedOff(request.LocalOnly ? "local1" : "origin1"), null, null));
        };
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/start", Handoff());
        host.Launch.Requests.TryDequeue(out var sent);

        await Assert.That(reply["result"]!["agent_id"]!.GetValue<string>()).IsEqualTo(LaunchedId);
        await Assert.That(probed.Single().LocalOnly).IsFalse();
        await Assert.That(sent!.DaemonName).IsEqualTo(host.Daemon.DaemonName);
        await Assert.That(sent.RepoPath).IsEqualTo(App);
        await Assert.That(sent.Prompt).IsEqualTo("Pick this up");
        await Assert.That(sent.Handoff).IsEqualTo(HandedOff("origin1") with { SourceSessionId = EndedId });
    }

    [Test]
    public async Task A_handoff_start_into_a_checkout_prepare_did_not_offer_is_refused_and_sends_nothing() {
        using var host = Handoffable();
        await host.InitializeAsync();

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", Handoff(App + "-elsewhere")));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("checkout_not_offered");
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    [Test]
    public async Task A_handoff_start_whose_origin_read_fails_is_refused_with_what_went_wrong() {
        using var host = Handoffable();
        host.ProbeHandoff = request => Task.FromResult<HandoffProbeReplyDto?>(request.LocalOnly
            ? new(null, null, HandedOff(), null, null)
            : new(null, "fatal: Authentication failed for 'https://github.com/kurrent-io/app.git/'", null, null, null));
        await host.InitializeAsync();

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", Handoff()));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo(HandoffProbe.OriginSignIn);
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    [Test]
    public async Task A_handoff_start_with_files_for_a_daemon_too_old_for_them_uploads_nothing() {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "notes.md");
        await File.WriteAllTextAsync(file, "# notes");
        using var host = Handoffable();
        host.Daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(
            daemon: host.Daemon.DaemonName, version: "1.0.0", serverUrl: ServerUrl, supportedVendors: ["claude"]));
        await host.InitializeAsync();
        var parameters = Handoff();
        parameters["attachments"] = new JsonArray(file);

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", parameters));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("attachments_unsupported");
        await Assert.That(host.Uploader.Uploads).IsEmpty();
    }

    [Test]
    public async Task A_handoff_start_whose_daemon_goes_during_the_upload_sends_no_launch() {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "notes.md");
        await File.WriteAllTextAsync(file, "# notes");
        using var host = Handoffable();
        host.Uploader.Handler = files => {
            host.Daemon.StatusSubject.OnNext(new(AttachState.Unreachable, "down", null));
            return new UploadOutcome(UploadKind.Uploaded, [.. files.Select((_, i) => $"att-{i}")], null);
        };
        await host.InitializeAsync();
        var parameters = Handoff();
        parameters["attachments"] = new JsonArray(file);

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", parameters));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("attachments_unsupported");
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    [Test]
    public async Task A_handoff_start_naming_a_runner_is_invalid() {
        using var host = Handoffable();
        await host.InitializeAsync();
        var parameters = Handoff();
        parameters["runner"] = host.Daemon.DaemonName;

        var reply = await host.CallAsync("agents/start", parameters);

        await Assert.That(reply["error"]!["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    [Test]
    public async Task A_start_that_hands_off_and_resumes_is_invalid() {
        using var host = Handoffable();
        await host.InitializeAsync();
        var parameters = Handoff();
        parameters["resume"] = new JsonObject { ["session_id"] = EndedId };

        var reply = await host.CallAsync("agents/start", parameters);

        await Assert.That(reply["error"]!["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
    }
}
