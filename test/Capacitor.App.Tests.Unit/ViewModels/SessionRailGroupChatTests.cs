using System.Collections.Frozen;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;
using DynamicData;
using Microsoft.Extensions.Time.Testing;

using TUnit.Assertions.Enums;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// A conversation is one rail row: the host's, carrying its participants' vendors.
public class SessionRailGroupChatTests {
    static SessionRailViewModel Build(IAgentDirectory directory) =>
        new(directory, _ => { }, _ => { }, TimeProvider.System);

    static AgentRow Row(string id, string vendor, AgentOrigin origin = AgentOrigin.Local, GroupChatMembershipDto? group = null) {
        var row = AgentRow.FromLocal(new(id, "agent", vendor, "/repo", "Running", null, null, null, DateTime.UtcNow, null, null),
            new RepoIdentity("path:/repo", "repo"));
        var lane = origin switch { AgentOrigin.Remote => "remote", AgentOrigin.Server => "server", _ => "local" };
        return row with { Key = $"{lane}:{id}", Origin = origin, GroupChat = group };
    }

    static GroupChatMembershipDto Host(params string[] vendors) =>
        new() { GroupId = "g1", Role = GroupChatRoles.Host, IsMain = true, ParticipantVendors = vendors };

    static GroupChatMembershipDto Participant() => new() { GroupId = "g1", Role = GroupChatRoles.Participant };

    static string Shown(SessionRailViewModel rail) =>
        string.Join(",", rail.Groups.SelectMany(g => g.Sessions).Select(s => s.Id).Order(StringComparer.Ordinal));

    static RailHarnessOption Option(SessionRailViewModel rail, string vendor) => rail.Harnesses.Single(h => h.Vendor == vendor);

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_participant_session_is_hidden_on_every_lane() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate([
                Row("host", "claude", group: Host("claude", "codex", "gemini")),
                Row("p1", "codex", group: Participant()),
                Row("p2", "gemini", AgentOrigin.Remote, Participant()),
                Row("s3", "codex", AgentOrigin.Server, Participant()),
            ]);
            using var rail = Build(directory);
            await Assert.That(Shown(rail)).IsEqualTo("host");

            rail.SelectedSessionKey = "local:p1";
            await Assert.That(Shown(rail)).IsEqualTo("host");
        });
    }

    /// Once the host has left, the main's row keeps the conversation: it shows, and the left host and the other guests do not.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task After_the_host_left_the_mains_row_keeps_the_group() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate([
                Row("host", "claude", group: Host("claude", "codex", "gemini") with { IsMain = false, Left = true }),
                Row("p1", "codex", group: Participant() with { IsMain = true }),
                Row("p2", "gemini", group: Participant()),
            ]);
            using var rail = Build(directory);

            await Assert.That(Shown(rail)).IsEqualTo("p1");
        });
    }

    /// The directory stamps a guest from the group the app holds, so it never shows on the rail while it launches.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_launching_guest_is_hidden_on_every_lane() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            const string server = "http://localhost:9999";
            var local = new FakeDaemonClientService();
            var remote = new FakeRemoteAgents();
            using var sessions = new FakeServerSessionsService();
            var held = new BehaviorSubject<IReadOnlyList<GroupChatDetailDto>>([]);
            using var directory = new AgentDirectory(local, remote, new FakeServerLane(), new RepoIdentityResolver(_ => null), p => p,
                "m1", server, new FakeTimeProvider(), sessions, heldGroups: held);
            local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(serverUrl: server));
            local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));
            sessions.ViewerIdsSubject.OnNext(new HashSet<string> { "me" });
            local.Agents.AddOrUpdate([LocalAgent("host", "s-host"), LocalAgent("guest-local", null)]);
            remote.Cache.AddOrUpdate(new AgentInstanceDto {
                AgentId = "guest-remote", Status = "Running", DaemonName = "elsewhere", OwnerUserId = "me", Vendor = "gemini",
                RepoOwner = "o", RepoName = "r",
            });
            var listed = new RepoSessionDto {
                SessionId = "s-host", Status = "active", AccessLevel = "full", Vendor = "claude", Title = "host",
                Owner = new() { UserId = "me", DisplayName = "Me" }, StartedAt = DateTimeOffset.UnixEpoch,
                LastActivityAt = DateTimeOffset.UnixEpoch, GroupChat = Host("claude", "codex", "gemini"),
            };
            sessions.LiveCache.AddOrUpdate(listed);
            sessions.MineLiveCache.AddOrUpdate(listed);
            using var rail = Build(directory);
            await Assert.That(Shown(rail)).IsEqualTo("guest-local,guest-remote,host");

            held.OnNext([new GroupChatDetailDto {
                GroupId = "g1", HostSessionId = "s-host", State = GroupChatStates.Open, MainParticipantId = "host", DaemonName = "mac",
                CreatedAt = DateTimeOffset.UnixEpoch, Turns = [],
                Participants = [
                    new() { ParticipantId = "host", Vendor = "claude", Model = "", IsHost = true, IsMain = true, State = GroupChatStates.Live, AgentId = "host" },
                    new() { ParticipantId = "p2", Vendor = "codex", Model = "", State = GroupChatStates.Launching, AgentId = "guest-local" },
                    new() { ParticipantId = "p3", Vendor = "gemini", Model = "", State = GroupChatStates.Invited, AgentId = "guest-remote" },
                ],
            }]);

            await Assert.That(Shown(rail)).IsEqualTo("host");
            rail.SelectedSessionKey = "local:guest-local";
            await Assert.That(Shown(rail)).IsEqualTo("host");
        });
    }

    static AgentStatusDto LocalAgent(string id, string? sessionId) => new(
        Id: id, Kind: "agent", Vendor: id == "host" ? "claude" : "codex", RepoPath: "/repo", Status: "Running",
        FlowRunId: null, FlowRole: null, Requester: null, CreatedAt: DateTime.UtcNow, Model: null, RequesterDisplay: null, SessionId: sessionId);

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_host_row_shows_its_participants_vendors() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate([
                Row("host", "claude", group: Host("claude", "codex", "gemini", "codex")),
                Row("solo", "claude"),
            ]);
            using var rail = Build(directory);
            var sessions = rail.Groups.SelectMany(g => g.Sessions).ToDictionary(s => s.Id);

            await Assert.That(sessions["host"].ParticipantVendors).IsEquivalentTo(new[] { "codex", "gemini" }, CollectionOrdering.Matching);
            await Assert.That(sessions["host"].RowAccessibleName).EndsWith(", with Codex, Gemini");
            await Assert.That(sessions["solo"].ParticipantVendors).IsEmpty();
            await Assert.That(sessions["solo"].RowAccessibleName).DoesNotContain("with");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_host_row_shows_three_vendors_then_a_count() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate(Row("host", "claude", group: Host("codex", "gemini", "grok", "kiro", "pi")));
            using var rail = Build(directory);
            var host = rail.Groups.SelectMany(g => g.Sessions).Single();

            await Assert.That(host.ShownParticipantVendors).IsEquivalentTo(new[] { "codex", "gemini", "grok" }, CollectionOrdering.Matching);
            await Assert.That(host.ParticipantOverflow).IsEqualTo("+2");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Filtering_to_a_participants_harness_keeps_the_host_row() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate([
                Row("host", "claude", group: Host("claude", "codex")),
                Row("p1", "codex", group: Participant()),
            ]);
            using var rail = Build(directory);

            await Option(rail, "codex").OnlyCommand.Execute();
            await Assert.That(Shown(rail)).IsEqualTo("host");
            await Assert.That(Option(rail, "codex").Count).IsEqualTo(1);
            await Assert.That(Option(rail, "claude").Count).IsEqualTo(1);

            await Option(rail, "gemini").OnlyCommand.Execute();
            await Assert.That(Shown(rail)).IsEqualTo("");
        });
    }

    /// A guest is hidden only behind a host row the rail shows; otherwise its session would have no row at all.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_participant_whose_host_row_is_not_shown_stays_listed() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate([
                Row("p1", "codex", group: Participant()),
                Row("p2", "gemini", group: Participant() with { GroupId = "g2" }),
                Row("host2", "claude", group: Host("gemini") with { GroupId = "g2" }),
            ]);
            using var rail = Build(directory);

            await Assert.That(Shown(rail)).IsEqualTo("host2,p1");
            await Assert.That(Option(rail, "codex").Count).IsEqualTo(1);
            await Assert.That(Option(rail, "gemini").Count).IsEqualTo(1);

            await Option(rail, "gemini").OnlyCommand.Execute();
            await Assert.That(Shown(rail)).IsEqualTo("host2");

            await Option(rail, "codex").OnlyCommand.Execute();
            await Assert.That(Shown(rail)).IsEqualTo("p1");

            directory.Rows.AddOrUpdate(Row("host1", "claude", group: Host("codex")));
            await Assert.That(Shown(rail)).IsEqualTo("host1");
        });
    }

    /// Rows outside a group admit by selection, state and harness alone.
    [Test]
    [Arguments(RailState.All, null, null, true)]
    [Arguments(RailState.Live, null, null, true)]
    [Arguments(RailState.Ended, null, null, false)]
    [Arguments(RailState.Ended, null, "local:a", true)]
    [Arguments(RailState.All, "codex", null, false)]
    [Arguments(RailState.All, "claude", null, true)]
    [Arguments(RailState.All, "codex", "local:a", true)]
    public async Task Rows_outside_a_group_filter_as_before(RailState state, string? shown, string? selected, bool admitted) {
        IReadOnlySet<string>? harnesses = shown is null ? null : new[] { shown }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        await Assert.That(SessionRailViewModel.Admits(state, harnesses, Row("a", "claude"), selected, FrozenDictionary<string, string>.Empty))
            .IsEqualTo(admitted);
    }
}
