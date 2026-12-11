using System.Text.Json.Nodes;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Ide;
using Capacitor.Client;
using Capacitor.Remote.Models;
using DynamicData;

namespace Capacitor.Cli.Tests.Unit.Ide;

public partial class IdeHostTests {
    const string EndedId = "sess-ended";

    static RepoSessionDto Ended(string machine = MachineHere, string status = "ended") => new() {
        SessionId = EndedId, Status = status, Vendor = "claude", Cwd = App,
        StartedAt = DateTimeOffset.UnixEpoch, LastActivityAt = DateTimeOffset.UnixEpoch,
        Recording = new RepoSessionRecordingDto { MachineId = machine, AccountId = "acct-1", ConfigDir = "/home/me/.claude" },
    };

    /// <summary>A host where everything a resume needs is in place: the server and the daemon both carry it, and the
    /// daemon is signed in to the same server.</summary>
    static Host Resumable(RepoSessionDto? session = null) {
        var host = new Host();
        host.Sessions.EndedCache.AddOrUpdate(session ?? Ended());
        host.Launch.Features = new HashSet<string>(StringComparer.Ordinal) { ResumeInPlaceWire.Capability };
        host.Daemon.StatusSubject.OnNext(new(AttachState.Connected, null, [ResumeInPlaceWire.Capability]));
        host.Daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(daemon: host.Daemon.DaemonName, serverUrl: ServerUrl));
        return host;
    }

    static JsonObject Resume(string sessionId = EndedId) => new() {
        ["resume"] = new JsonObject { ["session_id"] = sessionId }, ["prompt"] = "Carry on",
    };

    static async Task<JsonNode> PrepareResumeAsync(Host host, string sessionId = EndedId) =>
        (await host.CallAsync("agents/prepare_resume", new JsonObject { ["session_id"] = sessionId }))["result"]!;

    [Test]
    public async Task Prepare_resume_says_a_session_ended_here_can_resume_and_probes_its_recorded_store() {
        using var host = Resumable();
        ResumeProbeRequestDto? probed = null;
        host.ProbeResume = request => {
            probed = request;
            return Task.FromResult<ResumeProbeReplyDto?>(new(null));
        };
        await host.InitializeAsync();

        var result = await PrepareResumeAsync(host);

        await Assert.That(result["can_resume"]!.GetValue<bool>()).IsTrue();
        await Assert.That(result["refusal"]).IsNull();
        await Assert.That(probed).IsEqualTo(new ResumeProbeRequestDto(EndedId, "claude", App, "acct-1", "/home/me/.claude"));
    }

    [Test]
    [Arguments("session_not_found")]
    [Arguments("recorded_elsewhere")]
    [Arguments("not_ended")]
    [Arguments("server_unsupported")]
    [Arguments("daemon_unsupported")]
    [Arguments("daemon_on_another_server")]
    [Arguments("unknown")]
    [Arguments("resume_store_missing")]
    public async Task Prepare_resume_says_why_a_session_cannot_resume(string refusal) {
        using var host = Resumable(refusal switch {
            "recorded_elsewhere" => Ended(machine: "mach-there"),
            "not_ended"          => Ended(status: "active"),
            _                    => null,
        });
        switch (refusal) {
            case "server_unsupported":
                host.Launch.Features = new HashSet<string>(StringComparer.Ordinal);
                break;
            case "daemon_unsupported":
                host.Daemon.StatusSubject.OnNext(new(AttachState.Connected, null, []));
                break;
            case "daemon_on_another_server":
                host.Daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(daemon: host.Daemon.DaemonName, serverUrl: "https://elsewhere.example.com"));
                break;
            case "unknown":
                host.ProbeResume = _ => Task.FromResult<ResumeProbeReplyDto?>(null);
                break;
            case "resume_store_missing":
                host.ProbeResume = _ => Task.FromResult<ResumeProbeReplyDto?>(new(refusal));
                break;
        }

        await host.InitializeAsync();

        var result = await PrepareResumeAsync(host, refusal == "session_not_found" ? "sess-other" : EndedId);

        await Assert.That(result["can_resume"]!.GetValue<bool>()).IsFalse();
        await Assert.That(result["refusal"]!.GetValue<string>()).IsEqualTo(refusal);
    }

    [Test]
    public async Task A_resume_starts_the_sessions_vendor_where_it_ran_on_this_machine() {
        using var host = Resumable();
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/start", Resume());
        host.Launch.Requests.TryDequeue(out var sent);

        await Assert.That(reply["result"]!["agent_id"]!.GetValue<string>()).IsEqualTo(LaunchedId);
        await Assert.That(sent!.DaemonName).IsEqualTo(host.Daemon.DaemonName);
        await Assert.That(sent.RepoPath).IsEqualTo(App);
        await Assert.That(sent.Vendor).IsEqualTo("claude");
        await Assert.That(sent.Prompt).IsEqualTo("Carry on");
        await Assert.That(sent.Resume).IsEqualTo(new ResumeLaunchPayload(EndedId, App));
        await Assert.That(host.Directory.Placeholders.Single().Title).IsEqualTo("Carry on");
    }

    [Test]
    public async Task A_resume_the_daemon_refuses_is_refused_with_its_reason_and_sends_nothing() {
        using var host = Resumable();
        host.ProbeResume = _ => Task.FromResult<ResumeProbeReplyDto?>(new("resume_store_missing"));
        await host.InitializeAsync();

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", Resume()));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("resume_store_missing");
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    [Test]
    public async Task A_resume_with_files_is_refused_and_sends_nothing() {
        using var host = Resumable();
        await host.InitializeAsync();
        var parameters = Resume();
        parameters["attachments"] = new JsonArray("/tmp/a.png");

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", parameters));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo("attachments_unsupported");
        await Assert.That(host.Launch.Requests).IsEmpty();
        await Assert.That(host.Uploader.Uploads).IsEmpty();
    }

    [Test]
    public async Task A_resume_naming_where_or_with_what_is_invalid() {
        using var host = Resumable();
        await host.InitializeAsync();
        var parameters = Resume();
        parameters["vendor"] = "codex";

        var reply = await host.CallAsync("agents/start", parameters);

        await Assert.That(reply["error"]!["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
        await Assert.That(host.Launch.Requests).IsEmpty();
    }
}
