using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;
using DynamicData;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Client.Tests.Unit;

/// The listing is the one source of group membership: every lane's row takes it by session id.
public class AgentDirectoryGroupChatTests {
    const string Server = "http://localhost:9999";

    [Test]
    public async Task Membership_is_stamped_on_every_lane_by_session_id() {
        var (local, remote, sessions, dir) = Build();
        using var _d = dir;
        using var _s = sessions;
        Connect(local, Server);
        local.Agents.AddOrUpdate(LocalAgent("L", "s-host"));
        remote.Cache.AddOrUpdate(RemoteAgent("R", "s-codex"));
        Live(sessions, Listed("s-host", Membership(GroupChatRoles.Host)));
        Live(sessions, Listed("s-codex", Membership(GroupChatRoles.Participant)));

        await Assert.That(dir.Rows.Lookup("local:L").Value.GroupChat!.Role).IsEqualTo(GroupChatRoles.Host);
        await Assert.That(dir.Rows.Lookup("remote:R").Value.GroupChat!.Role).IsEqualTo(GroupChatRoles.Participant);
        await Assert.That(dir.Rows.Lookup("remote:R").Value.GroupChat!.GroupId).IsEqualTo("g1");
    }

    [Test]
    public async Task A_server_row_carries_its_listings_membership() {
        var (_, _, sessions, dir) = Build();
        using var _d = dir;
        using var _s = sessions;
        sessions.EndedCache.AddOrUpdate(Listed("s-old", Membership(GroupChatRoles.Participant)) with {
            Status = "ended", EndedAt = DateTimeOffset.UnixEpoch,
        });

        await Assert.That(dir.Rows.Lookup("server:s-old").Value.GroupChat!.Role).IsEqualTo(GroupChatRoles.Participant);
    }

    [Test]
    public async Task A_local_row_off_the_app_server_is_not_stamped() {
        var (local, _, sessions, dir) = Build();
        using var _d = dir;
        using var _s = sessions;
        Connect(local, "https://elsewhere.example");
        local.Agents.AddOrUpdate(LocalAgent("L", "s-host"));
        Live(sessions, Listed("s-host", Membership(GroupChatRoles.Host)));

        await Assert.That(dir.Rows.Lookup("local:L").Value.GroupChat).IsNull();
    }

    [Test]
    public async Task A_listing_without_the_field_leaves_rows_unmarked() {
        var (local, remote, sessions, dir) = Build();
        using var _d = dir;
        using var _s = sessions;
        Connect(local, Server);
        local.Agents.AddOrUpdate(LocalAgent("L", "s-host"));
        remote.Cache.AddOrUpdate(RemoteAgent("R", "s-codex"));
        Live(sessions, Listed("s-host", null));
        Live(sessions, Listed("s-codex", null));

        await Assert.That(dir.Rows.Items.Select(row => row.GroupChat)).All().Satisfy(group => group.IsNull());
        await Assert.That(dir.Rows.Count).IsEqualTo(2);
    }

    static (FakeDaemonClientService Local, FakeRemoteAgents Remote, FakeServerSessionsService Sessions, AgentDirectory Dir) Build() {
        var local = new FakeDaemonClientService();
        var remote = new FakeRemoteAgents();
        var sessions = new FakeServerSessionsService();
        var dir = new AgentDirectory(
            local, remote, new FakeServerLane(), new RepoIdentityResolver(_ => null), p => p,
            "m1", Server, new FakeTimeProvider(), sessions);
        return (local, remote, sessions, dir);
    }

    static void Connect(FakeDaemonClientService local, string serverUrl) {
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(serverUrl: serverUrl));
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));
    }

    static void Live(FakeServerSessionsService sessions, RepoSessionDto row) {
        sessions.LiveCache.AddOrUpdate(row);
        sessions.MineLiveCache.AddOrUpdate(row);
    }

    static GroupChatMembershipDto Membership(string role) => new() {
        GroupId = "g1", Role = role, IsMain = role == GroupChatRoles.Host, ParticipantVendors = ["claude", "codex"],
    };

    static RepoSessionDto Listed(string id, GroupChatMembershipDto? group) => new() {
        SessionId = id, Status = "active", AccessLevel = "full", Vendor = "claude", Title = id,
        Owner = new() { UserId = "me", DisplayName = "Me" },
        StartedAt = DateTimeOffset.UnixEpoch, LastActivityAt = DateTimeOffset.UnixEpoch, GroupChat = group,
    };

    static AgentStatusDto LocalAgent(string id, string sessionId) => new(
        Id: id, Kind: "agent", Vendor: "claude", RepoPath: "/r", Status: "Running",
        FlowRunId: null, FlowRole: null, Requester: null, CreatedAt: DateTime.UtcNow, Model: null,
        RequesterDisplay: null, SessionId: sessionId);

    static AgentInstanceDto RemoteAgent(string id, string sessionId) => new() {
        AgentId = id, Status = "Running", DaemonName = "elsewhere", OwnerUserId = "me", Vendor = "codex",
        RepoOwner = "o", RepoName = "r", SessionId = sessionId,
    };
}
