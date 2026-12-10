using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Ide;
using Capacitor.Client;
using Capacitor.Remote.Models;

namespace Capacitor.Cli.Tests.Unit.Ide;

public class SessionRowMappingTests {
    static AgentRow Row(AgentOrigin origin = AgentOrigin.Local, string status = "Running") => new(
        Key: "key-1", Origin: origin, Id: "id-1", SessionId: "session-1", Kind: "agent", Vendor: "vendor-1", Status: status,
        CreatedAt: new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), RepoPath: "/repo-path", Title: "title-1", Model: "model-1",
        RequesterDisplay: "requester-1", WorktreePath: "/worktree-1", WorkLocation: "/work-location", BorrowedFrom: "/borrowed",
        MachineBadge: "badge-1", RepoGroupKey: "repo:group-key", RepoGroupLabel: "repo-label-1", CheckoutKey: "checkout-key",
        CheckoutLabel: "checkout-label-1",
        AwaitingInput: false, LiveSubagents: 3, OwnerName: "owner-1", OwnerIsViewer: true,
        LastActivityAt: new DateTime(2026, 1, 3, 4, 5, 6, DateTimeKind.Utc), EndedAt: new DateTime(2026, 1, 4, 5, 6, 7, DateTimeKind.Utc),
        IsStale: true, IsTerminalSession: false, Branch: "branch-1",
        OwnerUserId: "user-1", AccountId: "account-1", AccountLabel: "account-label-1", DaemonName: "remote-daemon-1",
        KcapSessionId: "kcap-1", ContinuesKcapSessionId: "kcap-0", ListedSessionId: "listed-session-1",
        ListedPullRequests: new RepoSessionPullRequests([Pull(42)]),
        Recording: new RepoSessionRecordingDto { MachineId = "recorded-machine-1", DaemonName = "recorded-daemon-1", AccountId = "recorded-account-1" });

    static RepoSessionPullRequestDto Pull(int number) => new() {
        RepoHash = "hash-1", Owner = "acme", RepoName = "app", Number = number, Url = $"https://github.com/acme/app/pull/{number}", Title = "pull-title",
    };

    static SessionRow Map(AgentRow row, params string[] viewerIds) => SessionRowMapping.From(row, "machine-1", "daemon-1", viewerIds.ToHashSet());

    static JsonNode Wire(AgentRow row) => JsonSerializer.SerializeToNode(Map(row), IdeJsonContext.Default.SessionRow)!;

    [Test]
    public async Task Every_row_field_maps() {
        var expected = JsonNode.Parse("""
            {
              "id": "kcap-1",
              "origin": "local",
              "agent_id": "id-1",
              "session_id": "listed-session-1",
              "continues": "kcap-0",
              "kind": "agent",
              "vendor": "vendor-1",
              "status": "running",
              "title": "title-1",
              "model": "model-1",
              "branch": "branch-1",
              "repo_key": "repo:group-key",
              "repo_label": "repo-label-1",
              "worktree_path": "/worktree-1",
              "created_at": "2026-01-02T03:04:05Z",
              "last_activity_at": "2026-01-03T04:05:06Z",
              "ended_at": "2026-01-04T05:06:07Z",
              "awaiting_input": false,
              "live_subagents": 3,
              "is_stale": true,
              "is_ended": false,
              "is_terminal_session": false,
              "owner_user_id": "user-1",
              "owner_name": "owner-1",
              "owner_is_viewer": true,
              "daemon_name": "daemon-1",
              "machine_id": "machine-1",
              "account_id": "account-1",
              "account_label": "account-label-1",
              "pull_requests": [
                { "owner": "acme", "repo": "app", "number": 42, "url": "https://github.com/acme/app/pull/42" }
              ]
            }
            """);

        // The same row with every boolean flipped, so a mapping that swaps two of them fails one of the two.
        var flipped = Row(status: "Completed") with { AwaitingInput = true, IsStale = false, IsTerminalSession = true, OwnerIsViewer = false };
        var expectedFlipped = expected!.DeepClone();
        expectedFlipped["status"]              = "completed";
        expectedFlipped["awaiting_input"]      = true;
        expectedFlipped["is_stale"]            = false;
        expectedFlipped["is_ended"]            = true;
        expectedFlipped["is_terminal_session"] = true;
        expectedFlipped["owner_is_viewer"]     = false;

        await Assert.That(Wire(Row()).ToJsonString()).IsEqualTo(expected.ToJsonString());
        await Assert.That(Wire(flipped).ToJsonString()).IsEqualTo(expectedFlipped.ToJsonString());
    }

    [Test]
    public async Task Times_are_sent_as_utc_whatever_their_kind() {
        var utc         = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var unspecified = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);

        static string CreatedAt(DateTime value) => Wire(Row() with { CreatedAt = value })["created_at"]!.GetValue<string>();

        var mapped = Map(Row() with { CreatedAt = unspecified }).CreatedAt;
        await Assert.That(mapped.DateTime).IsEqualTo(unspecified);
        await Assert.That(mapped.Offset).IsEqualTo(TimeSpan.Zero);
        await Assert.That(CreatedAt(unspecified)).IsEqualTo("2026-01-02T03:04:05Z");
        await Assert.That(CreatedAt(utc)).IsEqualTo("2026-01-02T03:04:05Z");
        // Tells a conversion from a reinterpretation only where the local zone is not UTC.
        await Assert.That(CreatedAt(utc.ToLocalTime())).IsEqualTo("2026-01-02T03:04:05Z");
    }

    [Test]
    public async Task Origins_are_lowercase() {
        foreach (var origin in Enum.GetValues<AgentOrigin>())
            await Assert.That(Map(Row(origin)).Origin).IsEqualTo(origin.ToString().ToLowerInvariant());
    }

    [Test]
    public async Task Only_completed_rows_are_marked_ended() {
        await Assert.That(Map(Row(AgentOrigin.Server, "Completed")).IsEnded).IsTrue();
        await Assert.That(Map(Row(AgentOrigin.Local, "Completed")).IsEnded).IsTrue();
        await Assert.That(Map(Row(AgentOrigin.Local, "Failed")).IsEnded).IsFalse();
        await Assert.That(Map(Row(AgentOrigin.Local, "Running")).IsEnded).IsFalse();
    }

    [Test]
    [Arguments("Running", "running")]
    [Arguments("DaemonDown", "daemon_down")]
    [Arguments(AgentRow.ParkedStatus, "parked")]
    [Arguments("NeedsApproval", "NeedsApproval")]
    public async Task Known_statuses_go_out_as_snake_case_names_and_others_as_sent(string status, string expected) =>
        await Assert.That(Map(Row(status: status)).Status).IsEqualTo(expected);

    [Test]
    [Arguments("review-flow", "review_flow")]
    [Arguments("review", "review")]
    [Arguments("terminal", "terminal")]
    public async Task Known_kinds_go_out_as_snake_case_names_and_others_as_sent(string kind, string expected) =>
        await Assert.That(Map(Row() with { Kind = kind }).Kind).IsEqualTo(expected);

    [Test]
    public async Task A_server_row_names_the_daemon_machine_and_account_it_was_recorded_by() {
        var row = Map(AgentRow.FromServer(new RepoSessionDto {
            SessionId = "session-1", Status = "active", StartedAt = DateTimeOffset.UnixEpoch, LastActivityAt = DateTimeOffset.UnixEpoch,
            Recording = new RepoSessionRecordingDto { MachineId = "recorded-machine-1", DaemonName = "recorded-daemon-1", AccountId = "recorded-account-1" },
        }, hostedPresentation: false));

        await Assert.That(row.DaemonName).IsEqualTo("recorded-daemon-1");
        await Assert.That(row.MachineId).IsEqualTo("recorded-machine-1");
        await Assert.That(row.AccountId).IsEqualTo("recorded-account-1");
    }

    [Test]
    public async Task A_remote_row_names_its_own_daemon_and_no_machine() {
        var row = Map(Row(AgentOrigin.Remote) with { Recording = null });

        await Assert.That(row.DaemonName).IsEqualTo("remote-daemon-1");
        await Assert.That(row.MachineId).IsNull();
    }

    [Test]
    public async Task An_owner_the_listing_did_not_judge_is_judged_by_the_viewers_ids() {
        var unjudged = Row(AgentOrigin.Remote) with { OwnerIsViewer = null };

        await Assert.That(Map(unjudged).OwnerIsViewer).IsNull();
        await Assert.That(Map(unjudged, "user-1").OwnerIsViewer).IsTrue();
        await Assert.That(Map(unjudged, "user-2").OwnerIsViewer).IsFalse();
        await Assert.That(Map(Row(AgentOrigin.Remote) with { OwnerIsViewer = false }, "user-1").OwnerIsViewer).IsFalse();
    }

    [Test]
    public async Task Withheld_pull_requests_are_absent_rather_than_empty() {
        await Assert.That(Wire(Row() with { ListedPullRequests = RepoSessionPullRequests.Withheld }).AsObject().ContainsKey("pull_requests")).IsFalse();
        await Assert.That(Wire(Row() with { ListedPullRequests = null }).AsObject().ContainsKey("pull_requests")).IsFalse();
        await Assert.That(Wire(Row() with { ListedPullRequests = new RepoSessionPullRequests([]) })["pull_requests"]!.AsArray().Count).IsEqualTo(0);
    }

    /// A row whose lanes name no kcap id takes the one the server derives for its session, and a launch from a daemon too
    /// old to name one keeps its lane key until its session is known.
    [Test]
    public async Task The_id_falls_back_to_the_derived_one_then_the_lane_key() {
        var unnamed = Row() with { KcapSessionId = null, SessionId = "sess-1" };
        await Assert.That(Map(unnamed).Id).IsEqualTo("86000527-687b-5a3e-9323-dae0236b30ea");
        await Assert.That(Map(unnamed with { SessionId = null }).Id).IsEqualTo("key-1");
    }

    [Test]
    public async Task A_server_row_names_no_agent() {
        await Assert.That(Map(Row()).AgentId).IsEqualTo("id-1");
        await Assert.That(Map(Row(AgentOrigin.Server)).AgentId).IsNull();
    }

    /// The server spells a GUID agent id with dashes, and the agents stream names that agent without them.
    [Test]
    public async Task A_guid_agent_id_goes_out_without_dashes() {
        var id = Guid.NewGuid();

        await Assert.That(Map(Row(AgentOrigin.Remote) with { Id = id.ToString("D") }).AgentId).IsEqualTo(id.ToString("N"));
    }

    /// An unlisted row's session id goes out in the server's canonical form, as a listed one does.
    [Test]
    public async Task An_unlisted_session_id_is_canonical() =>
        await Assert.That(Map(Row() with { ListedSessionId = null, SessionId = "8BC7255F-2453-4EFD-A733-0AF4B6AE9F20" }).SessionId)
            .IsEqualTo("8bc7255f24534efda7330af4b6ae9f20");

    /// The host sends a row only when it differs from the one last sent, so equality has to see into the pull requests.
    [Test]
    public async Task Rows_compare_by_their_pull_requests_not_the_array() {
        await Assert.That(Map(Row())).IsEqualTo(Map(Row()));
        await Assert.That(Map(Row())).IsNotEqualTo(Map(Row() with { ListedPullRequests = new RepoSessionPullRequests([Pull(43)]) }));
        await Assert.That(Map(Row())).IsNotEqualTo(Map(Row() with { ListedPullRequests = RepoSessionPullRequests.Withheld }));
    }
}
