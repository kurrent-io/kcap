using System.Reactive.Subjects;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;
using DynamicData;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Client.Tests.Unit;

public class AgentDirectoryTests {
    const string Server = "http://localhost:9999"; // FakeDaemonClientService.Snap's default ServerUrl

    static AgentInstanceDto Remote(
            string id, string daemon = "work-mac", string owner = "u1", string status = "Running",
            string? sessionId = null) =>
        new() {
            AgentId = id, Status = status, DaemonName = daemon, OwnerUserId = owner, Vendor = "claude",
            RepoOwner = "o", RepoName = "r", SessionId = sessionId,
        };

    static (FakeDaemonClientService Local, FakeRemoteAgents Remote, FakeServerLane Lane, AgentDirectory Dir) Build(
            string? machineId = "m1") {
        var local = new FakeDaemonClientService();
        var remote = new FakeRemoteAgents();
        var lane = new FakeServerLane();
        var dir = new AgentDirectory(
            local, remote, lane, new RepoIdentityResolver(_ => null), p => p,
            () => machineId, Server, TimeProvider.System);
        return (local, remote, lane, dir);
    }

    static AgentStatusDto LocalAgent(string id, string? sessionId = null, string vendor = "claude", string status = "Running") => new(
        Id: id, Kind: "agent", Vendor: vendor, RepoPath: "/r", Status: status,
        FlowRunId: null, FlowRole: null, Requester: null, CreatedAt: DateTime.UtcNow, Model: null,
        RequesterDisplay: null, SessionId: sessionId);

    [Test]
    public async Task LocalAndRemoteRowsMerge() {
        var (local, remote, _, dir) = Build();
        using var _d = dir;
        local.Agents.AddOrUpdate(LocalAgent("a1"));
        remote.Cache.AddOrUpdate(Remote("b1"));
        await Assert.That(dir.Rows.Count).IsEqualTo(2);
        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("remote:b1").HasValue).IsTrue();
    }

    [Test]
    public async Task TwinAgentsSuppressWhileLocalConnected() {
        var (local, remote, _, dir) = Build();
        using var _d = dir;
        // Local daemon "daemon-a" on machine m1, connected, reporting Server.
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));
        remote.DaemonsSubject.OnNext([new DaemonInfo { Name = "daemon-a", MachineId = "m1", OwnerUserId = "u1", Connected = true }]);
        remote.Cache.AddOrUpdate(Remote("b1", daemon: "daemon-a"));
        remote.Cache.AddOrUpdate(Remote("b2", daemon: "home-pc"));

        await Assert.That(dir.Rows.Lookup("remote:b1").HasValue).IsFalse(); // twin's agent suppressed
        await Assert.That(dir.Rows.Lookup("remote:b2").HasValue).IsTrue();  // other machine stands
    }

    [Test]
    public async Task SuppressionLiftsWhenLocalUnreachable() {
        var (local, remote, _, dir) = Build();
        using var _d = dir;
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));
        remote.DaemonsSubject.OnNext([new DaemonInfo { Name = "daemon-a", MachineId = "m1", OwnerUserId = "u1", Connected = true }]);
        remote.Cache.AddOrUpdate(Remote("b1", daemon: "daemon-a"));
        await Assert.That(dir.Rows.Lookup("remote:b1").HasValue).IsFalse();

        local.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));
        await Assert.That(dir.Rows.Lookup("remote:b1").HasValue).IsTrue();
    }

    /// While the twin is proven, precedence flips WITH the local socket, one agent at a time:
    /// Connected shows the local row and suppresses the remote twin's; disconnected, the local row
    /// yields to the server's row for that SAME agent.
    [Test]
    public async Task ProvenTwinYieldsToTheServersRowOnceLocalDisconnects() {
        var (local, remote, _, dir) = Build();
        using var _d = dir;
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));
        local.Agents.AddOrUpdate(LocalAgent("a1"));
        remote.DaemonsSubject.OnNext([new DaemonInfo { Name = "daemon-a", MachineId = "m1", OwnerUserId = "u1", Connected = true }]);
        remote.Cache.AddOrUpdate(Remote("a1", daemon: "daemon-a"));

        // Twin proven, local Connected: the existing rule — local row shows, its remote twin
        // stays hidden.
        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("remote:a1").HasValue).IsFalse();

        local.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));

        // Local socket lost: the server's own row for this agent is the current one and wins.
        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsFalse();
        await Assert.That(dir.Rows.Lookup("remote:a1").HasValue).IsTrue();

        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/2"]));

        // Local reconnects: its retained row (never removed at the source, only suppressed while
        // disconnected) returns, and the remote twin's row is suppressed again.
        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("remote:a1").HasValue).IsFalse();
    }

    /// Missing server data is not evidence an agent ended: a private agent is never registered at
    /// all, and the registry has a seed gap after every connect. An unpaired local row therefore
    /// survives a proven twin's disconnect as display-only history, and a remote row that later
    /// disappears leaves the local one standing rather than erasing the session from view.
    [Test]
    public async Task ADisconnectedTwinKeepsLocalRowsTheServerHasNoRowFor() {
        var (local, remote, _, dir) = Build();
        using var _d = dir;
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));
        local.Agents.AddOrUpdate(LocalAgent("a1"));   // registered server-side
        local.Agents.AddOrUpdate(LocalAgent("p1"));   // private: never registered
        remote.DaemonsSubject.OnNext([new DaemonInfo { Name = "daemon-a", MachineId = "m1", OwnerUserId = "u1", Connected = true }]);
        remote.Cache.AddOrUpdate(Remote("a1", daemon: "daemon-a"));

        local.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));

        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsFalse(); // paired: the server's row wins
        await Assert.That(dir.Rows.Lookup("remote:a1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("local:p1").HasValue).IsTrue();  // unpaired: stands

        remote.Cache.RemoveKey("a1"); // the server's own view: this agent has ended

        await Assert.That(dir.Rows.Lookup("remote:a1").HasValue).IsFalse();
        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsTrue();
    }

    /// Proving the twin establishes correspondence with THAT daemon's rows and no others, so a
    /// same-id agent on a different daemon — a different agent that merely shares an id — can never
    /// stand in for the local one, however stale the local socket is.
    [Test]
    public async Task ADisconnectedTwinIgnoresASameIdAgentOnAnotherDaemon() {
        var (local, remote, _, dir) = Build();
        using var _d = dir;
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));
        local.Agents.AddOrUpdate(LocalAgent("x1"));
        remote.DaemonsSubject.OnNext([new DaemonInfo { Name = "daemon-a", MachineId = "m1", OwnerUserId = "u1", Connected = true }]);
        remote.Cache.AddOrUpdate(Remote("x1", daemon: "daemon-b", owner: "u2"));

        local.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));

        await Assert.That(dir.Rows.Lookup("local:x1").HasValue).IsTrue();  // no twin-side row for x1
        await Assert.That(dir.Rows.Lookup("remote:x1").HasValue).IsTrue();

        remote.Cache.AddOrUpdate(Remote("x1", daemon: "daemon-a")); // now the twin's OWN row for x1

        await Assert.That(dir.Rows.Lookup("local:x1").HasValue).IsFalse();
        await Assert.That(dir.Rows.Lookup("remote:x1").HasValue).IsTrue();
    }

    static (FakeDaemonClientService Local, FakeRemoteAgents Remote, BehaviorSubject<bool> Starting, AgentDirectory Dir) BuildRestarting(
            params string[] resuming) {
        var local = new FakeDaemonClientService();
        var remote = new FakeRemoteAgents();
        var starting = new BehaviorSubject<bool>(false);
        var dir = new AgentDirectory(
            local, remote, new FakeServerLane(), new RepoIdentityResolver(_ => null), p => p,
            () => "m1", Server, TimeProvider.System,
            localStarting: starting, resumingAgents: () => resuming.ToHashSet(StringComparer.Ordinal));
        return (local, remote, starting, dir);
    }

    static readonly DaemonInfo TwinDaemon = new() { Name = "daemon-a", MachineId = "m1", OwnerUserId = "u1", Connected = true };

    static void ConnectedWithTwinAgent(FakeDaemonClientService local, FakeRemoteAgents remote, AgentStatusDto agent) {
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));
        local.Agents.AddOrUpdate(agent);
        remote.DaemonsSubject.OnNext([TwinDaemon]);
        remote.Cache.AddOrUpdate(Remote(agent.Id, daemon: "daemon-a", sessionId: agent.SessionId));
    }

    /// While the daemon's process starts, an agent its own ledger is resuming is listed once, by the
    /// row the daemon last reported and as Resuming, never beside its twin's registry row. The
    /// registry row leaving is a takeover by that daemon, not the session ending.
    [Test]
    public async Task A_starting_daemon_lists_an_agent_it_is_resuming_once_as_resuming() {
        var (local, remote, starting, dir) = BuildRestarting("a1");
        using var _d = dir;
        ConnectedWithTwinAgent(local, remote, LocalAgent("a1", sessionId: "s1", status: "Idle") with { WorktreePath = "/r/.wt/a1", WorkLocation = "owned" });

        local.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));
        starting.OnNext(true);

        await Assert.That(dir.Rows.Count).IsEqualTo(1);
        var row = dir.Rows.Lookup("local:a1").Value;
        await Assert.That(row.Status).IsEqualTo("Resuming");
        await Assert.That(row.WorktreePath).IsEqualTo("/r/.wt/a1");
        await Assert.That(dir.Rows.Lookup("remote:a1").HasValue).IsFalse();
        await Assert.That(dir.IsProvenLocalTwin("a1")).IsTrue();

        starting.OnNext(false);
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));

        await Assert.That(dir.Rows.Lookup("local:a1").Value.Status).IsEqualTo("Idle");
    }

    /// The ledger is the evidence: an agent the starting daemon is not resuming keeps the
    /// disconnected rule, under which the twin's registry row stands for it.
    [Test]
    public async Task A_starting_daemon_does_not_stand_in_for_an_agent_it_is_not_resuming() {
        var (local, remote, starting, dir) = BuildRestarting();
        using var _d = dir;
        ConnectedWithTwinAgent(local, remote, LocalAgent("a1", sessionId: "s1"));

        local.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));
        starting.OnNext(true);

        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsFalse();
        await Assert.That(dir.Rows.Lookup("remote:a1").HasValue).IsTrue();
        await Assert.That(dir.IsProvenLocalTwin("a1")).IsFalse();
    }

    /// The local daemon steers an attached agent's terminal session but does not host it, and only the server can send to
    /// it. So once the twin's registry lists it, that row stands for it while the local socket is up, and its leaving
    /// is never read as this machine taking the agent over.
    [Test]
    public async Task An_attached_agent_the_twin_registers_is_listed_from_the_server() {
        var (local, remote, _, dir) = Build();
        using var _d = dir;
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));
        local.Agents.AddOrUpdate(new AgentStatusDto(
            "mod-1", "attached", "claude", null, "Running", null, null, null, DateTime.UtcNow, null, null,
            HasTerminal: false, SessionId: "s1"));
        remote.DaemonsSubject.OnNext([TwinDaemon]);

        var unregistered = dir.Rows.Lookup("local:mod-1").Value;
        await Assert.That(unregistered.IsAttached).IsTrue();
        await Assert.That(unregistered.RepoGroupKey).IsEqualTo("path:");

        remote.Cache.AddOrUpdate(Remote("mod-1", daemon: "daemon-a", sessionId: "s1") with { RepoOwner = null, RepoName = null, Attached = true });

        await Assert.That(dir.Rows.Lookup("local:mod-1").HasValue).IsFalse();
        var registered = dir.Rows.Lookup("remote:mod-1").Value;
        await Assert.That(registered.IsAttached).IsTrue();
        await Assert.That(registered.MachineBadge).IsNull();
        await Assert.That(registered.RepoGroupKey).IsEqualTo("path:");
        await Assert.That(dir.IsProvenLocalTwin("mod-1")).IsFalse();
    }

    /// The registry carries no turn verdict, so the row standing for an attached agent takes the one its daemon reports,
    /// turn by turn; another daemon's agent of the same id is a different session and takes nothing.
    [Test]
    public async Task An_attached_agents_registry_row_carries_the_turn_its_daemon_reports() {
        var (local, remote, _, dir) = Build();
        using var _d = dir;
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));
        static AgentStatusDto Steered(bool? awaitingInput) => new(
            "mod-1", "attached", "claude", null, "Running", null, null, null, DateTime.UnixEpoch, null, null,
            HasTerminal: false, SessionId: "s1", AwaitingInput: awaitingInput);
        local.Agents.AddOrUpdate(Steered(awaitingInput: false));
        remote.DaemonsSubject.OnNext([TwinDaemon]);
        remote.Cache.AddOrUpdate(Remote("mod-1", daemon: "daemon-a", sessionId: "s1") with { Attached = true });

        await Assert.That(dir.Rows.Lookup("remote:mod-1").Value.AwaitingInput).IsFalse();

        local.Agents.AddOrUpdate(Steered(awaitingInput: true));

        await Assert.That(dir.Rows.Lookup("remote:mod-1").Value.AwaitingInput).IsTrue();

        remote.Cache.AddOrUpdate(Remote("mod-1", daemon: "elsewhere", sessionId: "s2") with { Attached = true });

        await Assert.That(dir.Rows.Lookup("remote:mod-1").Value.AwaitingInput).IsNull();
    }

    /// The registry lists a killed daemon's agents live until the server notices the disconnect. With the twin
    /// neither serving nor starting, its rows read as not running, and only its rows: another daemon's agents are live.
    [Test]
    public async Task A_down_twins_registry_rows_read_daemon_not_running() {
        var (local, remote, starting, dir) = BuildRestarting();
        using var _d = dir;
        ConnectedWithTwinAgent(local, remote, LocalAgent("a1", sessionId: "s1"));
        remote.Cache.AddOrUpdate(Remote("b1", daemon: "home-pc"));

        local.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));

        await Assert.That(dir.Rows.Lookup("remote:a1").Value.Status).IsEqualTo(AgentRow.DaemonDownStatus);
        await Assert.That(dir.Rows.Lookup("remote:b1").Value.Status).IsEqualTo("Running");
        await Assert.That(dir.IsHostedNow(dir.Rows.Lookup("remote:a1").Value)).IsFalse();

        starting.OnNext(true);

        await Assert.That(dir.Rows.Lookup("remote:a1").Value.Status).IsEqualTo("Running");

        starting.OnNext(false);
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/2"]));

        await Assert.That(dir.Rows.Lookup("remote:a1").HasValue).IsFalse();
        await Assert.That(dir.Rows.Lookup("local:a1").Value.Status).IsEqualTo("Running");
    }

    /// A daemon the app rejects as incompatible is still running and serving the server, and a reconnect
    /// attempt's Connecting reports no outage of its own, so neither reads the twin's rows as not running.
    [Test]
    public async Task An_incompatible_or_reconnecting_twin_keeps_its_registry_rows_running() {
        var (local, remote, _, dir) = BuildRestarting();
        using var _d = dir;
        ConnectedWithTwinAgent(local, remote, LocalAgent("a1", sessionId: "s1"));

        local.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_incompatible", null, "0.0.1"));

        await Assert.That(dir.Rows.Lookup("remote:a1").Value.Status).IsEqualTo("Running");
        await Assert.That(dir.IsHostedNow(dir.Rows.Lookup("remote:a1").Value)).IsTrue();

        local.StatusSubject.OnNext(new(AttachState.Connecting, null, null));

        await Assert.That(dir.Rows.Lookup("remote:a1").Value.Status).IsEqualTo("Running");

        local.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));
        local.StatusSubject.OnNext(new(AttachState.Connecting, null, null));

        await Assert.That(dir.Rows.Lookup("remote:a1").Value.Status).IsEqualTo(AgentRow.DaemonDownStatus);
    }

    /// A restarting daemon drops off the server's registry before it comes back. The twin proven
    /// before is still its identity, so the agent is not listed twice in that gap.
    [Test]
    public async Task A_twin_that_leaves_the_registry_while_it_restarts_is_not_listed_twice() {
        var (local, remote, _, dir) = Build();
        using var _d = dir;
        ConnectedWithTwinAgent(local, remote, LocalAgent("a1", sessionId: "s1"));

        local.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));
        remote.DaemonsSubject.OnNext([]);

        await Assert.That(dir.Rows.Count).IsEqualTo(1);
        await Assert.That(dir.Rows.Lookup("remote:a1").HasValue).IsTrue();

        remote.DaemonsSubject.OnNext([TwinDaemon, TwinDaemon]);

        await Assert.That(dir.Rows.Count).IsEqualTo(1);
    }

    /// The registry names no worktree. The twin row that stands for a hidden local row carries the
    /// checkout its daemon reported for the same agent, so the session pane keeps it.
    [Test]
    public async Task The_twin_row_standing_for_a_hidden_local_row_keeps_its_worktree() {
        var (local, remote, _, dir) = Build();
        using var _d = dir;
        ConnectedWithTwinAgent(local, remote, LocalAgent("a1", sessionId: "s1") with { WorktreePath = "/r/.wt/a1", WorkLocation = "owned" });

        local.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));

        var row = dir.Rows.Lookup("remote:a1").Value;
        await Assert.That(row.WorktreePath).IsEqualTo("/r/.wt/a1");
        await Assert.That(row.WorkLocation).IsEqualTo("owned");
    }

    [Test]
    public async Task UncertainTwinFailsOpenToDuplicates() {
        var (local, remote, _, dir) = Build(machineId: null); // no persisted machine id
        using var _d = dir;
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));
        local.Agents.AddOrUpdate(LocalAgent("a1"));
        remote.DaemonsSubject.OnNext([new DaemonInfo { Name = "daemon-a", MachineId = "m1", OwnerUserId = "u1", Connected = true }]);
        remote.Cache.AddOrUpdate(Remote("a1", daemon: "daemon-a")); // same agent id, both lanes

        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("remote:a1").HasValue).IsTrue(); // two rows, never hidden
    }

    /// The daemon writes machine.json as it first registers, so the app can start before the id exists: the listing
    /// that registration brings still proves the twin.
    [Test]
    public async Task MachineIdWrittenAfterStartProvesTheTwinOnTheNextListing() {
        string? machineId = null;
        var local = new FakeDaemonClientService();
        var remote = new FakeRemoteAgents();
        using var dir = new AgentDirectory(
            local, remote, new FakeServerLane(), new RepoIdentityResolver(_ => null), p => p,
            () => machineId, Server, TimeProvider.System);
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "s1"));
        remote.Cache.AddOrUpdate(Remote("a1", daemon: "daemon-a", sessionId: "s1"));
        await Assert.That(dir.Rows.Lookup("remote:a1").HasValue).IsTrue();

        machineId = "m1";
        remote.DaemonsSubject.OnNext([new DaemonInfo { Name = "daemon-a", MachineId = "m1", OwnerUserId = "u1", Connected = true }]);

        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("remote:a1").HasValue).IsFalse();
        await Assert.That(dir.IsProvenLocalTwin("a1")).IsTrue();
    }

    [Test]
    public async Task EndedRemoteAgentsAreNotRows() {
        var (_, remote, _, dir) = Build();
        using var _d = dir;
        remote.Cache.AddOrUpdate(Remote("b1", status: "Completed"));
        await Assert.That(dir.Rows.Count).IsEqualTo(0);
    }

    [Test]
    public async Task LowercaseIdleRemoteAgentsRemainVisibleAndUseTheCanonicalStatus() {
        var (_, remote, _, dir) = Build();
        using var _d = dir;
        remote.Cache.AddOrUpdate(Remote("b1", status: "idle"));

        await Assert.That(dir.Rows.Lookup("remote:b1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("remote:b1").Value.Status).IsEqualTo("Idle");
    }

    [Test]
    public async Task NoOpRecomputeSkipsUpdateChanges() {
        var (_, remote, _, dir) = Build();
        using var _d = dir;
        remote.Cache.AddOrUpdate(Remote("b1"));
        await Assert.That(dir.Rows.Lookup("remote:b1").HasValue).IsTrue();

        var updateCount = 0;
        using var sub = dir.Rows.Connect().Subscribe(changes => {
            foreach (var change in changes)
                if (change.Reason == ChangeReason.Update) updateCount++;
        });

        remote.DaemonsSubject.OnNext([]); // recompute runs again; b1's row is unchanged

        await Assert.That(updateCount).IsEqualTo(0);
    }

    [Test]
    public async Task RemoteStaleTracksLane() {
        var (_, _, lane, dir) = Build();
        using var _d = dir;
        bool? stale = null;
        using var sub = dir.RemoteStale.Subscribe(s => stale = s);
        await Assert.That(stale).IsTrue();
        lane.StatusSubject.OnNext(new(ServerLaneState.Connected));
        await Assert.That(stale).IsFalse();
    }

    /// The twin row (id "z9", same session) is unproven — no matching DaemonInfo/local-connected
    /// state — so both rows stand; SessionAgents must still resolve the tie to the LOCAL row's id.
    [Test]
    public async Task Session_agents_maps_every_row_with_a_session_and_prefers_the_local_row_on_a_tie() {
        var (local, remote, _, dir) = Build();
        using var _d = dir;
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap()); // the daemon is on the app's server
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "s1"));
        remote.Cache.AddOrUpdate(Remote("z9", daemon: "elsewhere", owner: "u2", sessionId: "s1"));
        remote.Cache.AddOrUpdate(Remote("r2", daemon: "elsewhere", owner: "u2", sessionId: "s2"));

        IReadOnlyDictionary<string, string>? map = null;
        using var sub = dir.SessionAgents.Subscribe(m => map = m);

        await Assert.That(map!["s1"]).IsEqualTo("a1");
        await Assert.That(map["s2"]).IsEqualTo("r2");
        await Assert.That(dir.VendorOfSession("s2")).IsNotNull();
    }

    /// A session id is unique only within one server. While the local daemon reports another one,
    /// its rows carry that server's ids, so a server-lane session sharing an id is the remote row's
    /// — resolving it to the local agent stamps that session's cards and its rail pip onto an
    /// unrelated process.
    [Test]
    public async Task Server_session_lookups_skip_local_rows_while_the_daemon_is_on_another_server() {
        var (local, remote, _, dir) = Build();
        using var _d = dir;
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(serverUrl: "http://elsewhere:8080"));
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "s1", vendor: "codex"));
        remote.Cache.AddOrUpdate(Remote("r1", daemon: "elsewhere", owner: "u2", sessionId: "s1"));

        IReadOnlyDictionary<string, string>? map = null;
        using var sub = dir.SessionAgents.Subscribe(m => map = m);

        await Assert.That(map!["s1"]).IsEqualTo("r1");
        await Assert.That(dir.VendorOfSession("s1")).IsEqualTo("claude");

        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());

        await Assert.That(map["s1"]).IsEqualTo("a1");
        await Assert.That(dir.VendorOfSession("s1")).IsEqualTo("codex");
    }

    /// Twin proof is a takeover verdict, so the pairing alone is not enough: with the local socket
    /// down, a remote row retiring is the server's own verdict on the agent and the local row that
    /// stands is history. A local row that has itself finished says the same.
    [Test]
    public async Task Twin_proof_needs_the_local_lane_connected_and_the_agent_live_on_it() {
        var (local, remote, _, dir) = Build();
        using var _d = dir;
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));
        local.Agents.AddOrUpdate(LocalAgent("a1"));
        remote.DaemonsSubject.OnNext([new DaemonInfo { Name = "daemon-a", MachineId = "m1", OwnerUserId = "u1", Connected = true }]);
        remote.Cache.AddOrUpdate(Remote("a1", daemon: "daemon-a"));

        await Assert.That(dir.IsProvenLocalTwin("a1")).IsTrue();

        local.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));
        await Assert.That(dir.IsProvenLocalTwin("a1")).IsFalse();

        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/2"]));
        await Assert.That(dir.IsProvenLocalTwin("a1")).IsTrue();

        local.Agents.AddOrUpdate(LocalAgent("a1", status: "Completed"));
        await Assert.That(dir.IsProvenLocalTwin("a1")).IsFalse();
    }

    /// DaemonClientService.Apply(Connected) publishes Snapshots, Agents, and Pending before Status
    /// flips to Connected. That sequence must never briefly emit the twin's remote row while
    /// Snapshots has set the server URL ahead of Status.
    [Test]
    public async Task LocalConnectSequenceDoesNotFlashRemoteTwinRowsBeforeStatusFlips() {
        var (local, remote, _, dir) = Build();
        using var _d = dir;
        remote.DaemonsSubject.OnNext([new DaemonInfo { Name = "daemon-a", MachineId = "m1", OwnerUserId = "u1", Connected = true }]);
        remote.Cache.AddOrUpdate(Remote("a1", daemon: "daemon-a", status: "idle"));

        // While local is still Connecting (no snapshot yet), twin is unproven; once the Connected
        // frame's snapshot lands, the twin's remote row is suppressed immediately without waiting
        // for the trailing Status flip.
        var recording = false;
        var sawRemoteTwin = false;
        using var sub = dir.Rows.Connect().Subscribe(_ => {
            if (recording && dir.Rows.Lookup("remote:a1").HasValue) sawRemoteTwin = true;
        });

        recording = true;
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        await Assert.That(dir.Rows.Lookup("remote:a1").HasValue).IsFalse();

        local.Agents.AddOrUpdate(LocalAgent("a1"));
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));

        await Assert.That(sawRemoteTwin).IsFalse();
        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("remote:a1").HasValue).IsFalse();
    }

    // ── the server lane ────────────────────────────────────────────────────────────────────────

    static (FakeDaemonClientService Local, FakeRemoteAgents Remote, FakeServerSessionsService Sessions, FakeTimeProvider Time, AgentDirectory Dir)
        BuildWithSessions() {
        var local = new FakeDaemonClientService();
        var remote = new FakeRemoteAgents();
        var sessions = new FakeServerSessionsService();
        var time = new FakeTimeProvider();
        var dir = new AgentDirectory(
            local, remote, new FakeServerLane(), new RepoIdentityResolver(_ => null), p => p,
            () => "m1", Server, time, sessions);
        return (local, remote, sessions, time, dir);
    }

    static RepoSessionDto Listed(string id, string status = "ended", string owner = "me", string ownerName = "Alexey") => new() {
        SessionId = id, Status = status, AccessLevel = "full", Vendor = "claude", Title = id,
        Owner = new() { UserId = owner, DisplayName = ownerName, AvatarUrl = $"https://avatars.example/{owner}" },
        StartedAt = DateTimeOffset.UnixEpoch, LastActivityAt = DateTimeOffset.UnixEpoch,
        EndedAt = status == "ended" ? DateTimeOffset.UnixEpoch : null,
    };

    /// The local daemon connected and reporting the app's own server.
    static void LocalConnected(FakeDaemonClientService local) {
        local.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        local.StatusSubject.OnNext(new(AttachState.Connected, null, ["status/1"]));
    }

    /// A live session of the viewer's: in the unfiltered listing and in the Mine one.
    static void MineLive(FakeServerSessionsService sessions, string id) {
        var row = Listed(id, "active");
        sessions.LiveCache.AddOrUpdate(row);
        sessions.MineLiveCache.AddOrUpdate(row);
    }

    /// A registry read that fails or a lane blip makes the registry stale, not the session ended:
    /// while the listing says live, the retained row stands and the server row stays hidden.
    [Test]
    public async Task A_stale_registry_row_stays_while_the_listing_says_live() {
        var (_, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        remote.Cache.AddOrUpdate(Remote("r1", daemon: "elsewhere", owner: "me", sessionId: "S"));
        MineLive(sessions, "S");
        await Assert.That(dir.Rows.Lookup("remote:r1").HasValue).IsTrue();

        remote.CurrentSubject.OnNext(false);

        await Assert.That(dir.Rows.Lookup("remote:r1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("server:S").HasValue).IsFalse();
    }

    /// The registry names the owner before the listing names the session: the viewer's own agent on
    /// another machine shows under Mine from its first row, a teammate's waits for the listing.
    [Test]
    public async Task An_unlisted_registry_row_of_the_viewers_stays_under_Mine() {
        var (_, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { "me" });
        remote.Cache.AddOrUpdate(Remote("r1", daemon: "elsewhere", owner: "me"));
        remote.Cache.AddOrUpdate(Remote("r2", daemon: "elsewhere", owner: "u2"));

        await Assert.That(dir.Rows.Lookup("remote:r1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("remote:r2").HasValue).IsFalse();
    }

    /// A daemon row knows when its agent registered, not when it last did anything; the listing does.
    [Test]
    public async Task A_hosted_row_takes_its_listings_activity_time() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S"));
        var row = Listed("S", "active") with { LastActivityAt = new DateTimeOffset(2026, 10, 24, 9, 30, 0, TimeSpan.Zero) };
        sessions.LiveCache.AddOrUpdate(row);
        sessions.MineLiveCache.AddOrUpdate(row);

        await Assert.That(dir.Rows.Lookup("local:a1").Value.LastActivityAt).IsEqualTo(new DateTime(2026, 10, 24, 9, 30, 0, DateTimeKind.Utc));
    }

    /// The registry's session start holds even when no listing names the session, as for a resumed agent the
    /// server still lists as ended.
    [Test]
    public async Task An_unlisted_remote_row_takes_the_registrys_session_start() {
        var (_, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { "me" });
        remote.Cache.AddOrUpdate(Remote("r1", daemon: "elsewhere", owner: "me", sessionId: "S") with {
            RegisteredAt = new DateTime(2026, 11, 10, 9, 46, 0, DateTimeKind.Utc),
            SessionStartedAt = new DateTimeOffset(2026, 11, 4, 16, 52, 0, TimeSpan.Zero),
        });

        await Assert.That(dir.Rows.Lookup("remote:r1").Value.CreatedAt).IsEqualTo(new DateTime(2026, 11, 4, 16, 52, 0, DateTimeKind.Utc));
    }

    /// A server that sends no session start: a daemon reconnect re-registers every agent, so the registry's
    /// time is not when the session was created, and the listing's start stands in.
    [Test]
    public async Task A_remote_row_takes_its_listings_start_time() {
        var (_, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        remote.Cache.AddOrUpdate(Remote("r1", daemon: "elsewhere", owner: "me", sessionId: "S") with {
            RegisteredAt = new DateTime(2026, 11, 10, 9, 46, 0, DateTimeKind.Utc),
        });
        var row = Listed("S", "active") with { StartedAt = new DateTimeOffset(2026, 10, 20, 8, 0, 0, TimeSpan.Zero) };
        sessions.LiveCache.AddOrUpdate(row);
        sessions.MineLiveCache.AddOrUpdate(row);

        await Assert.That(dir.Rows.Lookup("remote:r1").Value.CreatedAt).IsEqualTo(new DateTime(2026, 10, 20, 8, 0, 0, DateTimeKind.Utc));
    }

    /// The listing's start stands in only for a missing registry start, never for an earlier one.
    [Test]
    public async Task A_remote_rows_registry_start_outranks_its_listings() {
        var (_, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        remote.Cache.AddOrUpdate(Remote("r1", daemon: "elsewhere", owner: "me", sessionId: "S") with {
            RegisteredAt = new DateTime(2026, 11, 10, 9, 46, 0, DateTimeKind.Utc),
            SessionStartedAt = new DateTimeOffset(2026, 11, 5, 8, 0, 0, TimeSpan.Zero),
        });
        var row = Listed("S", "active") with { StartedAt = new DateTimeOffset(2026, 11, 4, 8, 0, 0, TimeSpan.Zero) };
        sessions.LiveCache.AddOrUpdate(row);
        sessions.MineLiveCache.AddOrUpdate(row);

        await Assert.That(dir.Rows.Lookup("remote:r1").Value.CreatedAt).IsEqualTo(new DateTime(2026, 11, 5, 8, 0, 0, DateTimeKind.Utc));
    }

    /// The tone cache marks a hosted row from its listing, so the daemon row carries the listing's PR links.
    [Test]
    public async Task A_hosted_row_takes_its_listings_pull_requests() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S"));
        var prs = new RepoSessionPullRequests([new() { RepoHash = "h", Owner = "o", RepoName = "r", Number = 7, State = "open" }]);
        var row = Listed("S", "active") with { PullRequests = prs };
        sessions.LiveCache.AddOrUpdate(row);
        sessions.MineLiveCache.AddOrUpdate(row);

        await Assert.That(dir.Rows.Lookup("local:a1").Value.ListedPullRequests).IsEqualTo(prs);
    }

    /// A hosted row from another machine has no worktree here, so the listing's branch is all its
    /// PR readers have to find a PR opened since the listing.
    [Test]
    public async Task A_hosted_row_takes_its_listings_branch() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S"));
        var row = Listed("S", "active") with { Branch = "feature/x" };
        sessions.LiveCache.AddOrUpdate(row);
        sessions.MineLiveCache.AddOrUpdate(row);

        await Assert.That(dir.Rows.Lookup("local:a1").Value.Branch).IsEqualTo("feature/x");
    }

    /// A session the server lists with no daemon behind it has no agent here to answer for it: its
    /// permission requests get no card and no pip.
    [Test]
    public async Task A_server_row_is_not_a_session_agent() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S1"));
        MineLive(sessions, "S2");
        IReadOnlyDictionary<string, string>? map = null;
        using var sub = dir.SessionAgents.Subscribe(m => map = m);

        await Assert.That(map!["S1"]).IsEqualTo("a1");
        await Assert.That(map.ContainsKey("S2")).IsFalse();
    }

    /// The daemon reports a hook's GUID as spelled; the server files it as 32 hex digits. One session, one row.
    [Test]
    public async Task A_local_row_matches_its_server_row_whatever_the_guid_spelling() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "0D1E2F30-4455-6677-8899-AABBCCDDEEFF"));
        MineLive(sessions, "0d1e2f30445566778899aabbccddeeff");

        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("server:0d1e2f30445566778899aabbccddeeff").HasValue).IsFalse();
    }

    [Test]
    public async Task Server_rows_appear_beside_daemon_rows() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        local.Agents.AddOrUpdate(LocalAgent("a1"));
        sessions.EndedCache.AddOrUpdate(Listed("S1"));
        MineLive(sessions, "S2");

        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("server:S1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("server:S1").Value.IsEndedSession).IsTrue();
        await Assert.That(dir.Rows.Lookup("server:S2").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("server:S2").Value.IsTerminalSession).IsTrue();
    }

    [Test]
    public async Task A_live_local_row_hides_the_server_row_for_its_session() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S"));
        MineLive(sessions, "S");

        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("server:S").HasValue).IsFalse();
    }

    [Test]
    public async Task A_completed_local_row_yields_to_the_server_row() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S", status: "Completed"));
        sessions.EndedCache.AddOrUpdate(Listed("S"));

        await Assert.That(dir.Rows.Lookup("server:S").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsFalse();
    }

    /// A session the agent resumes is live again, whatever the app saw of its earlier end.
    [Test]
    public async Task A_resumed_session_reads_live_again() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        MineLive(sessions, "S");
        dir.NoteFinished("S");
        await Assert.That(dir.Rows.Lookup("server:S").Value.IsEndedSession).IsTrue();

        local.Agents.AddOrUpdate(LocalAgent("a2", sessionId: "S"));
        local.Agents.RemoveKey("a2");

        await Assert.That(dir.Rows.Lookup("server:S").Value.IsEndedSession).IsFalse();
    }

    /// A registry row only disappears; the accepted stop the app reports is what ends the session.
    [Test]
    public async Task A_noted_remote_stop_reads_ended_and_a_bare_registry_removal_does_not() {
        var (_, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        remote.Cache.AddOrUpdate(Remote("r1", daemon: "work-mac", owner: "me", sessionId: "S"));
        MineLive(sessions, "S");

        remote.Cache.RemoveKey("r1");
        await Assert.That(dir.Rows.Lookup("server:S").Value.IsEndedSession).IsFalse();

        dir.NoteFinished("S");
        await Assert.That(dir.Rows.Lookup("server:S").Value.IsEndedSession).IsTrue();
    }

    /// The listing names the repository but no checkout, and often no cwd: the server row that
    /// replaces a finished daemon row keeps what that row reported.
    [Test]
    public async Task The_server_row_keeps_the_checkout_its_daemon_row_reported() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        var running = LocalAgent("a1", sessionId: "S") with {
            RepoPath = "/dev/shop-api", WorktreePath = "/dev/shop-api/wt/agent-1", WorkLocation = "owned", Branch = "kcap/agent-1" };
        local.Agents.AddOrUpdate(running);
        MineLive(sessions, "S");

        local.Agents.AddOrUpdate(running with { Status = "Completed" });
        sessions.LiveCache.RemoveKey("S");
        sessions.MineLiveCache.RemoveKey("S");
        sessions.EndedCache.AddOrUpdate(Listed("S"));
        local.Agents.RemoveKey("a1");

        var server = dir.Rows.Lookup("server:S").Value;
        await Assert.That(server.RepoPath).IsEqualTo("/dev/shop-api");
        await Assert.That(server.WorktreePath).IsEqualTo("/dev/shop-api/wt/agent-1");
        await Assert.That(server.Branch).IsEqualTo("kcap/agent-1");
    }

    [Test]
    public async Task The_server_row_keeps_the_repository_a_registry_row_reported() {
        var (_, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        remote.Cache.AddOrUpdate(Remote("r1", daemon: "work-mac", owner: "me", sessionId: "S") with { RepoPath = "/Users/me/shop-api" });
        MineLive(sessions, "S");
        await Assert.That(dir.Rows.Lookup("remote:r1").HasValue).IsTrue();

        remote.Cache.RemoveKey("r1");
        sessions.LiveCache.RemoveKey("S");
        sessions.MineLiveCache.RemoveKey("S");
        sessions.EndedCache.AddOrUpdate(Listed("S"));

        await Assert.That(dir.Rows.Lookup("server:S").Value.RepoPath).IsEqualTo("/Users/me/shop-api");
    }

    /// Until the twin is proven both lanes can list one session; the registry row carries no
    /// worktree, so it must not replace the checkout the local row reported.
    [Test]
    public async Task An_unproven_twins_registry_row_leaves_the_local_checkout_in_place() {
        var (local, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S") with { WorktreePath = "/r/.wt/a1", WorkLocation = "owned" });
        remote.Cache.AddOrUpdate(Remote("a1", daemon: "unproven", owner: "me", sessionId: "S") with { RepoPath = "/r" });
        MineLive(sessions, "S");
        await Assert.That(dir.Rows.Lookup("remote:a1").HasValue).IsTrue();

        local.Agents.RemoveKey("a1");
        remote.Cache.RemoveKey("a1");
        sessions.LiveCache.RemoveKey("S");
        sessions.MineLiveCache.RemoveKey("S");
        sessions.EndedCache.AddOrUpdate(Listed("S"));

        await Assert.That(dir.Rows.Lookup("server:S").Value.WorktreePath).IsEqualTo("/r/.wt/a1");
    }

    /// Another daemon's registry row for the same session is not a twin, and its repository is a path on
    /// its own machine: it must not pair with the local row's worktree, in either arrival order.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_registry_row_from_another_machine_does_not_split_the_local_checkout(bool remoteFirst) {
        var (local, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        MineLive(sessions, "S");
        void AddLocal() => local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S") with { WorktreePath = "/r/.wt/a1", WorkLocation = "owned" });
        void AddRemote() => remote.Cache.AddOrUpdate(Remote("z9", daemon: "elsewhere", owner: "me", sessionId: "S") with { RepoPath = "/home/other/r" });
        if (remoteFirst) { AddRemote(); AddLocal(); } else { AddLocal(); AddRemote(); }

        local.Agents.RemoveKey("a1");
        remote.Cache.RemoveKey("z9");
        sessions.LiveCache.RemoveKey("S");
        sessions.MineLiveCache.RemoveKey("S");
        sessions.EndedCache.AddOrUpdate(Listed("S"));

        var row = dir.Rows.Lookup("server:S").Value;
        await Assert.That(row.RepoPath).IsEqualTo("/r");
        await Assert.That(row.WorktreePath).IsEqualTo("/r/.wt/a1");
    }

    /// A resumed session reported from another worktree is another checkout: the branch the earlier one
    /// was on does not carry over to it when nothing reports one, while the same worktree keeps its branch.
    [Test]
    [Arguments("/r/.wt/a2", null)]
    [Arguments("/r/.wt/a1", "feature")]
    public async Task A_kept_branch_carries_over_only_within_the_same_worktree(string resumedWorktree, string? expectedBranch) {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        MineLive(sessions, "S");
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S") with { WorktreePath = "/r/.wt/a1", Branch = "feature" });
        local.Agents.RemoveKey("a1");
        local.Agents.AddOrUpdate(LocalAgent("a2", sessionId: "S") with { WorktreePath = resumedWorktree });

        local.Agents.RemoveKey("a2");
        sessions.LiveCache.RemoveKey("S");
        sessions.MineLiveCache.RemoveKey("S");
        sessions.EndedCache.AddOrUpdate(Listed("S"));

        var row = dir.Rows.Lookup("server:S").Value;
        await Assert.That(row.WorktreePath).IsEqualTo(resumedWorktree);
        await Assert.That(row.Branch).IsEqualTo(expectedBranch);
    }

    /// A local row is the daemon's own account of the checkout: an agent resumed in the checkout itself names no
    /// worktree, and that replaces the worktree an earlier launch of the session reported.
    [Test]
    public async Task A_local_row_running_in_place_replaces_a_kept_worktree() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        MineLive(sessions, "S");
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S") with { WorktreePath = "/r/.wt/a1", WorkLocation = "owned", Branch = "feature" });
        local.Agents.RemoveKey("a1");
        local.Agents.AddOrUpdate(LocalAgent("a2", sessionId: "S"));

        local.Agents.RemoveKey("a2");
        sessions.LiveCache.RemoveKey("S");
        sessions.MineLiveCache.RemoveKey("S");
        sessions.EndedCache.AddOrUpdate(Listed("S"));

        var row = dir.Rows.Lookup("server:S").Value;
        await Assert.That(row.RepoPath).IsEqualTo("/r");
        await Assert.That(row.WorktreePath).IsNull();
        await Assert.That(row.Branch).IsNull();
    }

    /// A registry row never names a worktree, so it says nothing about a local agent running in place: it replaces
    /// neither that checkout nor its branch, whichever row arrives first.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_registry_row_leaves_a_local_in_place_checkout_and_its_branch(bool remoteFirst) {
        var (local, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        MineLive(sessions, "S");
        void AddLocal() => local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S") with { Branch = "feature" });
        void AddRemote() => remote.Cache.AddOrUpdate(Remote("z9", daemon: "elsewhere", owner: "me", sessionId: "S") with { RepoPath = "/home/other/r" });
        if (remoteFirst) { AddRemote(); AddLocal(); } else { AddLocal(); AddRemote(); }

        local.Agents.RemoveKey("a1");
        remote.Cache.RemoveKey("z9");
        sessions.LiveCache.RemoveKey("S");
        sessions.MineLiveCache.RemoveKey("S");
        sessions.EndedCache.AddOrUpdate(Listed("S"));

        var row = dir.Rows.Lookup("server:S").Value;
        await Assert.That(row.RepoPath).IsEqualTo("/r");
        await Assert.That(row.Branch).IsEqualTo("feature");
    }

    /// Without a worktree the repository is the checkout: a registry row for another repository does not inherit the
    /// branch an earlier registry row's listing reported.
    [Test]
    public async Task A_branch_does_not_carry_over_between_repositories_without_worktrees() {
        var (_, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        sessions.LiveCache.AddOrUpdate(Listed("S", "active") with { Branch = "feature" });
        sessions.MineLiveCache.AddOrUpdate(Listed("S", "active") with { Branch = "feature" });
        remote.Cache.AddOrUpdate(Remote("b1", daemon: "home-pc", owner: "me", sessionId: "S") with { RepoPath = "/home/a" });
        sessions.LiveCache.AddOrUpdate(Listed("S", "active"));
        sessions.MineLiveCache.AddOrUpdate(Listed("S", "active"));
        remote.Cache.RemoveKey("b1");
        remote.Cache.AddOrUpdate(Remote("b2", daemon: "home-pc", owner: "me", sessionId: "S") with { RepoPath = "/home/b" });

        remote.Cache.RemoveKey("b2");
        sessions.LiveCache.RemoveKey("S");
        sessions.MineLiveCache.RemoveKey("S");
        sessions.EndedCache.AddOrUpdate(Listed("S"));

        var row = dir.Rows.Lookup("server:S").Value;
        await Assert.That(row.RepoPath).IsEqualTo("/home/b");
        await Assert.That(row.Branch).IsNull();
    }

    /// A registry row still listing the session as running lags the local daemon that finished it, so it does not
    /// undo the local completion; a live local row does.
    [Test]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task Only_a_live_local_row_undoes_a_local_completion(bool localResumes, bool ended) {
        var (local, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        remote.CurrentSubject.OnNext(true);
        MineLive(sessions, "S");
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S"));
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S", status: "Completed"));
        // The daemon drops its completed row before the lagging registry row arrives.
        local.Agents.RemoveKey("a1");
        remote.Cache.AddOrUpdate(Remote("z9", daemon: "unproven", owner: "me", sessionId: "S"));
        remote.Cache.RemoveKey("z9");
        if (localResumes) {
            local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S"));
            local.Agents.RemoveKey("a1");
        }

        await Assert.That(dir.Rows.Lookup("server:S").Value.IsEndedSession).IsEqualTo(ended);
    }

    /// The finished mark covers the listing's lag, not the session's future: once the daemon has dropped its completed
    /// row and the hold has passed, a listing that still says active stands, as for a session resumed in a terminal.
    [Test]
    public async Task A_finished_mark_lapses_once_the_listing_has_had_time_to_fold_the_end() {
        var (local, _, sessions, time, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        MineLive(sessions, "S");
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S"));
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S", status: "Completed"));
        local.Agents.RemoveKey("a1");

        time.Advance(AgentDirectory.FinishedHold - TimeSpan.FromSeconds(1));
        await Assert.That(dir.Rows.Lookup("server:S").Value.IsEndedSession).IsTrue();

        time.Advance(TimeSpan.FromSeconds(2));
        await Assert.That(dir.Rows.Lookup("server:S").Value.IsEndedSession).IsFalse();
    }

    /// While the daemon still reports the agent completed its evidence is current, so the mark holds past the hold.
    [Test]
    public async Task A_completed_row_the_daemon_still_holds_keeps_the_session_ended() {
        var (local, _, sessions, time, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        MineLive(sessions, "S");
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S"));
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S", status: "Completed"));

        time.Advance(AgentDirectory.FinishedHold * 3);

        await Assert.That(dir.Rows.Lookup("server:S").Value.IsEndedSession).IsTrue();
    }

    /// The daemon's paths are protected session content like the listing's own branch: a viewer the
    /// server now lists below full access gets none of them.
    [Test]
    public async Task The_kept_checkout_is_withheld_below_full_access() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S") with { WorktreePath = "/r/wt/agent-1", Branch = "kcap/agent-1" });
        MineLive(sessions, "S");

        local.Agents.RemoveKey("a1");
        sessions.LiveCache.RemoveKey("S");
        sessions.MineLiveCache.RemoveKey("S");
        sessions.EndedCache.AddOrUpdate(Listed("S") with { AccessLevel = "overview" });

        var server = dir.Rows.Lookup("server:S").Value;
        await Assert.That(server.WorktreePath).IsNull();
        await Assert.That(server.Branch).IsNull();
    }

    [Test]
    public async Task A_failed_local_row_keeps_hiding_the_server_row() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S", status: "Failed"));
        sessions.EndedCache.AddOrUpdate(Listed("S"));

        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("server:S").HasValue).IsFalse();
    }

    [Test]
    public async Task A_cached_local_row_yields_to_an_ended_server_row_and_keeps_an_active_one_hidden() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S"));
        local.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));

        sessions.EndedCache.AddOrUpdate(Listed("S"));
        await Assert.That(dir.Rows.Lookup("server:S").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsFalse();

        sessions.EndedCache.RemoveKey("S");
        MineLive(sessions, "S");
        await Assert.That(dir.Rows.Lookup("local:a1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("server:S").HasValue).IsFalse();
    }

    [Test]
    public async Task A_retained_registry_row_yields_to_the_server_row() {
        var (_, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        remote.CurrentSubject.OnNext(false);
        remote.Cache.AddOrUpdate(Remote("b1", daemon: "home-pc", sessionId: "S"));
        sessions.EndedCache.AddOrUpdate(Listed("S"));

        await Assert.That(dir.Rows.Lookup("server:S").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("remote:b1").HasValue).IsFalse();

        remote.CurrentSubject.OnNext(true);
        await Assert.That(dir.Rows.Lookup("remote:b1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("server:S").HasValue).IsFalse();
    }

    /// Neither lane names an attached agent's checkout, but the listing knows its session's, so the agent sits in that
    /// repository's group, and in the same worktree, where the session's own row sits when nothing steers it.
    [Test]
    public async Task An_attached_agent_takes_its_sessions_repository_from_the_listing() {
        var (_, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        var listed = Listed("S", "active") with {
            Cwd = "/w/kcap-cli/.claude/worktrees/fine-mat/src", Repo = new() { Hash = "h", Owner = "kurrent-io", Name = "kcap-cli" },
        };
        sessions.LiveCache.AddOrUpdate(listed);
        sessions.MineLiveCache.AddOrUpdate(listed);
        remote.Cache.AddOrUpdate(Remote("mod-1", daemon: "elsewhere", owner: "me", sessionId: "S") with { RepoOwner = null, RepoName = null, Attached = true });

        var row = dir.Rows.Lookup("remote:mod-1").Value;
        var own = AgentRow.FromServer(listed, hostedPresentation: false);
        await Assert.That((row.RepoGroupKey, row.RepoGroupLabel, row.RepoPath, row.WorktreePath))
            .IsEqualTo((own.RepoGroupKey, own.RepoGroupLabel, own.RepoPath, own.WorktreePath));
        await Assert.That(row.RepoGroupKey).IsEqualTo("repo:kurrent-io/kcap-cli");
        await Assert.That(row.RepoPath).IsEqualTo("/w/kcap-cli");
        await Assert.That(row.WorktreePath).IsEqualTo("/w/kcap-cli/.claude/worktrees/fine-mat");
        await Assert.That(row.MachineBadge).IsNull();
        await Assert.That(dir.Rows.Lookup("server:S").HasValue).IsFalse();
    }

    /// The registry can name an attached agent's repository, from its session, and still no checkout: the listing's cwd
    /// names that, and the registry's group stands.
    [Test]
    public async Task An_attached_agent_the_registry_names_a_repository_for_takes_its_checkout_from_the_listing() {
        var (_, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        var listed = Listed("S", "active") with { Cwd = "/w/kcap-cli/.claude/worktrees/fine-mat/src" };
        sessions.LiveCache.AddOrUpdate(listed);
        sessions.MineLiveCache.AddOrUpdate(listed);
        remote.Cache.AddOrUpdate(Remote("mod-1", daemon: "elsewhere", owner: "me", sessionId: "S") with {
            RepoOwner = "kurrent-io", RepoName = "kcap-cli", Attached = true,
        });

        var row = dir.Rows.Lookup("remote:mod-1").Value;
        await Assert.That(row.RepoGroupKey).IsEqualTo("repo:kurrent-io/kcap-cli");
        await Assert.That(row.RepoPath).IsEqualTo("/w/kcap-cli");
        await Assert.That(row.WorktreePath).IsEqualTo("/w/kcap-cli/.claude/worktrees/fine-mat");
    }

    /// The registry can name an attached agent's repository and its checkout, and still no worktree: the listing's cwd
    /// names that, inside the same checkout.
    [Test]
    public async Task An_attached_agent_the_registry_names_a_checkout_for_takes_its_worktree_from_the_listing() {
        var (_, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        var listed = Listed("S", "active") with { Cwd = "/w/kcap-cli/.claude/worktrees/fine-mat/src" };
        sessions.LiveCache.AddOrUpdate(listed);
        sessions.MineLiveCache.AddOrUpdate(listed);
        remote.Cache.AddOrUpdate(Remote("mod-1", daemon: "elsewhere", owner: "me", sessionId: "S") with {
            RepoOwner = "kurrent-io", RepoName = "kcap-cli", RepoPath = "/w/kcap-cli", Attached = true,
        });

        var row = dir.Rows.Lookup("remote:mod-1").Value;
        await Assert.That(row.RepoGroupKey).IsEqualTo("repo:kurrent-io/kcap-cli");
        await Assert.That(row.RepoPath).IsEqualTo("/w/kcap-cli");
        await Assert.That(row.WorktreePath).IsEqualTo("/w/kcap-cli/.claude/worktrees/fine-mat");
    }

    /// Disconnecting steering leaves the session running in its terminal, so its own row reads as a terminal session
    /// at once: no hand-over grace, which is for an agent a daemon hosts.
    [Test]
    public async Task A_session_whose_steering_ends_reads_as_a_terminal_session_at_once() {
        var (_, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        MineLive(sessions, "S");
        remote.Cache.AddOrUpdate(Remote("mod-1", daemon: "elsewhere", owner: "me", sessionId: "S") with { Attached = true });
        await Assert.That(dir.Rows.Lookup("server:S").HasValue).IsFalse();

        remote.Cache.RemoveKey("mod-1");

        await Assert.That(dir.Rows.Lookup("server:S").Value.IsTerminalSession).IsTrue();
    }

    [Test]
    public async Task A_server_row_keeps_hosted_presentation_within_the_grace() {
        var (local, _, sessions, time, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S"));
        MineLive(sessions, "S");
        await Assert.That(dir.Rows.Lookup("server:S").HasValue).IsFalse();

        local.Agents.RemoveKey("a1");
        await Assert.That(dir.Rows.Lookup("server:S").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("server:S").Value.IsTerminalSession).IsFalse();

        time.Advance(AgentDirectory.HandoverGrace + TimeSpan.FromSeconds(1));
        await Assert.That(dir.Rows.Lookup("server:S").Value.IsTerminalSession).IsTrue();
    }

    /// A reviewer the daemon parks between rounds leaves its registry, so past the grace only the listing stands
    /// for it, and that listing says it is parked.
    [Test]
    public async Task A_parked_participant_past_the_grace_reads_parked_rather_than_a_terminal_session() {
        var (local, _, sessions, time, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S"));
        var parked = Listed("S", "active") with { Parked = true };
        sessions.LiveCache.AddOrUpdate(parked);
        sessions.MineLiveCache.AddOrUpdate(parked);

        local.Agents.RemoveKey("a1");
        time.Advance(AgentDirectory.HandoverGrace + TimeSpan.FromSeconds(1));

        var row = dir.Rows.Lookup("server:S").Value;
        await Assert.That(row.IsTerminalSession).IsFalse();
        await Assert.That(row.Status).IsEqualTo(AgentRow.ParkedStatus);
    }

    /// A registry row names no worktree; the listing's cwd fills that in, while the repository the
    /// daemon reported still stands.
    [Test]
    public async Task The_server_row_that_replaces_a_registry_row_takes_the_listings_worktree() {
        var (_, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        remote.Cache.AddOrUpdate(Remote("b1", daemon: "home-pc", owner: "me", sessionId: "S") with { RepoPath = "/home/r" });
        sessions.LiveCache.AddOrUpdate(Listed("S", "active") with { Cwd = "/home/r/.capacitor/worktrees/agent-b1" });
        sessions.MineLiveCache.AddOrUpdate(Listed("S", "active") with { Cwd = "/home/r/.capacitor/worktrees/agent-b1" });

        remote.Cache.RemoveKey("b1");
        sessions.LiveCache.RemoveKey("S");
        sessions.MineLiveCache.RemoveKey("S");
        sessions.EndedCache.AddOrUpdate(Listed("S") with { Cwd = "/home/r/.capacitor/worktrees/agent-b1" });

        var row = dir.Rows.Lookup("server:S").Value;
        await Assert.That(row.RepoPath).IsEqualTo("/home/r");
        await Assert.That(row.WorktreePath).IsEqualTo("/home/r/.capacitor/worktrees/agent-b1");
    }

    /// The listing's worktree fills a registry row's gap only when it is a worktree of the repository that row named;
    /// another checkout's worktree must not pair with it. The daemon's machine decides path identity, not this host:
    /// a repository that differs only in case is another repository there.
    [Test]
    [Arguments("/elsewhere")]
    [Arguments("/home/R")]
    public async Task The_listings_worktree_from_another_repository_is_not_paired_with_a_registry_row(string listedRepo) {
        var (_, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        var cwd = $"{listedRepo}/.capacitor/worktrees/agent-b1";
        remote.Cache.AddOrUpdate(Remote("b1", daemon: "home-pc", owner: "me", sessionId: "S") with { RepoPath = "/home/r" });
        sessions.LiveCache.AddOrUpdate(Listed("S", "active") with { Cwd = cwd });
        sessions.MineLiveCache.AddOrUpdate(Listed("S", "active") with { Cwd = cwd });

        remote.Cache.RemoveKey("b1");
        sessions.LiveCache.RemoveKey("S");
        sessions.MineLiveCache.RemoveKey("S");
        sessions.EndedCache.AddOrUpdate(Listed("S") with { Cwd = cwd });

        var row = dir.Rows.Lookup("server:S").Value;
        await Assert.That(row.RepoPath).IsEqualTo("/home/r");
        await Assert.That(row.WorktreePath).IsNull();
    }

    /// A local agent that resumed in the checkout itself names no worktree; the listing's older worktree cwd must not
    /// stand in for it once the local row is gone.
    [Test]
    public async Task The_listings_worktree_does_not_replace_a_local_in_place_checkout() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        const string cwd = "/r/.capacitor/worktrees/agent-1";
        sessions.LiveCache.AddOrUpdate(Listed("S", "active") with { Cwd = cwd });
        sessions.MineLiveCache.AddOrUpdate(Listed("S", "active") with { Cwd = cwd });
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S"));

        local.Agents.RemoveKey("a1");
        sessions.LiveCache.RemoveKey("S");
        sessions.MineLiveCache.RemoveKey("S");
        sessions.EndedCache.AddOrUpdate(Listed("S") with { Cwd = cwd });

        var row = dir.Rows.Lookup("server:S").Value;
        await Assert.That(row.RepoPath).IsEqualTo("/r");
        await Assert.That(row.WorktreePath).IsNull();
    }

    /// A directory that never saw the daemon row, as after an app restart, describes the session
    /// from the listing alone.
    [Test]
    public async Task An_ended_session_no_daemon_row_reported_takes_its_checkout_from_the_listing() {
        var (_, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        sessions.EndedCache.AddOrUpdate(Listed("S") with { Cwd = "/r/.capacitor/worktrees/agent-1", Branch = "capacitor/agent-1" });

        var row = dir.Rows.Lookup("server:S").Value;
        await Assert.That(row.RepoPath).IsEqualTo("/r");
        await Assert.That(row.WorktreePath).IsEqualTo("/r/.capacitor/worktrees/agent-1");
        await Assert.That(row.Branch).IsEqualTo("capacitor/agent-1");
    }

    [Test]
    public async Task Mine_hides_a_teammates_hosted_row_and_keeps_unknown_local_rows() {
        var (local, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        sessions.LiveCache.AddOrUpdate(Listed("S1", "active", owner: "other", ownerName: "Tony Young"));
        MineLive(sessions, "S2");
        remote.Cache.AddOrUpdate(Remote("b1", daemon: "home-pc", owner: "other", sessionId: "S1"));
        remote.Cache.AddOrUpdate(Remote("b2", daemon: "home-pc", owner: "other", sessionId: "S9"));
        remote.Cache.AddOrUpdate(Remote("b3", daemon: "home-pc", sessionId: "S2"));
        local.Agents.AddOrUpdate(LocalAgent("a2"));
        local.Pending.AddOrUpdate(new PendingLaunchDto("p1", "claude", "/r", "Launching", DateTime.UtcNow, "spawned"));

        await Assert.That(dir.Rows.Lookup("remote:b1").HasValue).IsFalse(); // the listing names another owner
        await Assert.That(dir.Rows.Lookup("remote:b2").HasValue).IsFalse(); // not listed: unknown on the registry lane
        await Assert.That(dir.Rows.Lookup("remote:b3").HasValue).IsTrue();  // the viewer's own
        await Assert.That(dir.Rows.Lookup("local:a2").HasValue).IsTrue();   // not listed: presumed the viewer's
        await Assert.That(dir.Rows.Lookup("pending:p1").HasValue).IsTrue();

        sessions.Scope = RailScope.Team;
        await Assert.That(dir.Rows.Lookup("remote:b1").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("remote:b2").HasValue).IsTrue();
    }

    [Test]
    public async Task Ownership_comes_from_the_scoped_listing_without_owner_ids() {
        var (local, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        sessions.LiveCache.AddOrUpdate(Listed("S1", "active", owner: "other", ownerName: "Tony Young"));
        MineLive(sessions, "S2");
        remote.Cache.AddOrUpdate(Remote("b1", daemon: "home-pc", owner: "other", sessionId: "S1"));
        local.Agents.AddOrUpdate(LocalAgent("a2", sessionId: "S2"));

        await Assert.That(dir.Rows.Lookup("remote:b1").HasValue).IsFalse();
        var mine = dir.Rows.Lookup("local:a2").Value;
        await Assert.That(mine.OwnerIsViewer).IsTrue();
        await Assert.That(mine.OwnerName).IsEqualTo("Alexey");
        await Assert.That(mine.OwnerUserId).IsEqualTo("me");

        sessions.Scope = RailScope.Team;
        var theirs = dir.Rows.Lookup("remote:b1").Value;
        await Assert.That(theirs.OwnerName).IsEqualTo("Tony Young");
        await Assert.That(theirs.OwnerAvatarUrl).IsEqualTo("https://avatars.example/other");
        await Assert.That(theirs.OwnerIsViewer).IsNull();
        sessions.ViewerIdsSubject.OnNext(new HashSet<string>(["me"]));
        await Assert.That(dir.Rows.Lookup("remote:b1").Value.OwnerIsViewer).IsFalse();
    }

    [Test]
    public async Task Server_keys_are_not_normalised() {
        var (_, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        sessions.EndedCache.AddOrUpdate(Listed("ABC"));
        sessions.EndedCache.AddOrUpdate(Listed("abc"));

        await Assert.That(dir.Rows.Lookup("server:ABC").HasValue).IsTrue();
        await Assert.That(dir.Rows.Lookup("server:abc").HasValue).IsTrue();
    }

    /// A short run can leave before the listing first names its session; the checkout its daemon row reported is kept
    /// all the same, under the spelling the server lists the session by.
    [Test]
    public async Task A_row_that_leaves_before_its_first_listing_keeps_its_checkout() {
        var (local, _, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        const string guid = "0d1e2f30-4455-6677-8899-aabbccddeeff";
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: guid) with { WorktreePath = "/r/.wt/a1", WorkLocation = "owned", Branch = "feature" });

        local.Agents.RemoveKey("a1");
        sessions.EndedCache.AddOrUpdate(Listed("0d1e2f30445566778899aabbccddeeff"));

        var row = dir.Rows.Lookup("server:0d1e2f30445566778899aabbccddeeff").Value;
        await Assert.That(row.RepoPath).IsEqualTo("/r");
        await Assert.That(row.WorktreePath).IsEqualTo("/r/.wt/a1");
        await Assert.That(row.Branch).IsEqualTo("feature");
    }

    /// A registry row beside a local row for the same session replaces nothing the local row reported, not even the
    /// branch: the registry carries the listing's branch, which must not displace the daemon's own.
    [Test]
    public async Task A_registry_row_does_not_displace_the_local_daemons_branch() {
        var (local, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(local);
        sessions.LiveCache.AddOrUpdate(Listed("S", "active") with { Branch = "main" });
        sessions.MineLiveCache.AddOrUpdate(Listed("S", "active") with { Branch = "main" });
        local.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S") with { Branch = "feature" });
        remote.Cache.AddOrUpdate(Remote("z9", daemon: "unproven", owner: "me", sessionId: "S") with { RepoPath = "/r" });

        local.Agents.RemoveKey("a1");
        remote.Cache.RemoveKey("z9");
        sessions.LiveCache.RemoveKey("S");
        sessions.MineLiveCache.RemoveKey("S");
        sessions.EndedCache.AddOrUpdate(Listed("S") with { Branch = "main" });

        await Assert.That(dir.Rows.Lookup("server:S").Value.Branch).IsEqualTo("feature");
    }

    /// A registry row carries the listing's branch, not its own, so the branch kept from it is only an earlier
    /// listing's: a newer listing's branch replaces it, while a branch the local daemon reported still stands.
    [Test]
    [Arguments(false, "renamed")]
    [Arguments(true, "feature")]
    public async Task Only_a_daemon_reported_branch_outranks_a_newer_listing(bool local, string expected) {
        var (localDaemon, remote, sessions, _, dir) = BuildWithSessions();
        using var _d = dir;
        using var _s = sessions;
        LocalConnected(localDaemon);
        sessions.LiveCache.AddOrUpdate(Listed("S", "active") with { Branch = "feature" });
        sessions.MineLiveCache.AddOrUpdate(Listed("S", "active") with { Branch = "feature" });
        if (local) localDaemon.Agents.AddOrUpdate(LocalAgent("a1", sessionId: "S") with { Branch = "feature" });
        else remote.Cache.AddOrUpdate(Remote("b1", daemon: "home-pc", owner: "me", sessionId: "S") with { RepoPath = "/home/r" });

        if (local) localDaemon.Agents.RemoveKey("a1"); else remote.Cache.RemoveKey("b1");
        sessions.LiveCache.RemoveKey("S");
        sessions.MineLiveCache.RemoveKey("S");
        sessions.EndedCache.AddOrUpdate(Listed("S") with { Branch = "renamed" });

        await Assert.That(dir.Rows.Lookup("server:S").Value.Branch).IsEqualTo(expected);
    }
}
