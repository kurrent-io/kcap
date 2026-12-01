using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Cli.Core.PullRequests;
using Capacitor.Remote.Models;
using DynamicData;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.App.Tests.Unit;

/// The remote host's dependencies, held together so a test disposes them once. The lane stays
/// unconnected unless a test connects it, so a row that carries a session id dials nothing and the
/// routing assertions stay deterministic; a test that follows a group passes the lane it connects.
sealed class RemoteHost : IDisposable {
    readonly FakeServerLane _lane;
    readonly SessionAccessService _access;
    readonly FakePermissionService _permissions = new();

    public RemoteHost(FakeServerLane? lane = null, FakeAgentDirectory? directory = null) {
        _lane = lane ?? new FakeServerLane();
        Directory = directory ?? new FakeAgentDirectory();
        _access = new SessionAccessService(_lane, new FakeTimeProvider());
    }

    public FakeServerLane Lane => _lane;
    /// Drives the chat polls of every workspace New builds.
    public FakeTimeProvider Time { get; } = new();
    /// What New's workspaces read as the session's detail; a null detail fails the read.
    public SessionDetailFetch Detail { get; set; } = new(null);

    public FakeAgentDirectory Directory { get; }
    public SessionAccessService Access => _access;
    public FakeServerSessionsService Sessions { get; } = new();
    public FakeWorkContextSource WorkSource { get; } = new();

    // A separate overload rather than an optional parameter: the factory parameter takes this
    // as a method group, and that conversion needs an exact one-argument signature.
    public RemoteSessionViewModel New(string agentId) => New(agentId, null);

    /// A session id only where a test needs one: it is what a local row is compared against
    /// before the removal counts as an origin change rather than an ended session.
    public RemoteSessionViewModel New(string agentId, string? sessionId, IPullRequestSource? pullRequests = null, ComposerDrafts? drafts = null) {
        var row = AgentRow.FromRemote(new AgentInstanceDto {
            AgentId = agentId, SessionId = sessionId, Status = "Running", DaemonName = "work-mac", OwnerUserId = "u1",
            Vendor = "claude", RegisteredAt = DateTime.UtcNow,
        });
        Directory.Rows.AddOrUpdate(row);
        return new RemoteSessionViewModel(row, Directory, _access, _permissions, WorkspaceFixtures.NewActions(), _lane,
            FakeSessionEvents.Paged(_ => Task.FromResult(Detail)), new RecordingOpener(), Time, WorkSource,
            () => new FakeTerminalSurface(), pullRequests: pullRequests, drafts: drafts);
    }

    /// A workspace over the given row that follows its group through the given services.
    public RemoteSessionViewModel New(AgentRow row, GroupChatServices groupChat, SessionEventsReader readEvents, TimeProvider time) {
        Directory.Rows.AddOrUpdate(row);
        return new RemoteSessionViewModel(row, Directory, _access, _permissions, WorkspaceFixtures.NewActions(), _lane, readEvents,
            new RecordingOpener(), time, WorkSource, () => new FakeTerminalSurface(), remoteAgents: groupChat.RemoteAgents, groupChat: groupChat);
    }

    /// A workspace over a remote launch's placeholder, before the registry lists the agent.
    public RemoteSessionViewModel NewPlaceholder(string agentId) {
        var row = AgentRow.RemotePlaceholder(agentId, "work-mac", "claude", "/w/r", null, null, DateTime.UtcNow,
            new RepoIdentity("daemon:u1/work-mac:/w/r", "r"), "u1/work-mac");
        Directory.Rows.AddOrUpdate(row);
        return new RemoteSessionViewModel(row, Directory, _access, _permissions, WorkspaceFixtures.NewActions(), _lane,
            FakeSessionEvents.Paged(_ => Task.FromResult(new SessionDetailFetch(null))), new RecordingOpener(), new FakeTimeProvider(), WorkSource,
            () => new FakeTerminalSurface());
    }

    /// A session-only workspace over a row the server lists with no daemon behind it.
    public RemoteSessionViewModel NewServer(string sessionId, string status = "ended") {
        var row = ServerRow(sessionId, status);
        Directory.Rows.AddOrUpdate(row);
        return new RemoteSessionViewModel(row, Directory, _access, _permissions, WorkspaceFixtures.NewActions(), _lane,
            FakeSessionEvents.Paged(_ => Task.FromResult(new SessionDetailFetch(null))), new RecordingOpener(), new FakeTimeProvider(), WorkSource,
            () => new FakeTerminalSurface());
    }

    public static AgentRow ServerRow(string sessionId, string status = "ended") =>
        AgentRow.FromServer(new RepoSessionDto {
            SessionId = sessionId, Status = status, Vendor = "claude", Title = "Ended session",
            Owner = new() { UserId = "u1", DisplayName = "Alexey" },
            StartedAt = DateTimeOffset.UnixEpoch, LastActivityAt = DateTimeOffset.UnixEpoch.AddHours(1),
            EndedAt = status == "ended" ? DateTimeOffset.UnixEpoch.AddHours(1) : null,
            Repo = new() { Hash = "h", Owner = "kurrent-io", Name = "kcap-cli" },
        }, hostedPresentation: false);

    public void Dispose() {
        _access.Dispose();
        _permissions.Dispose();
        Directory.Dispose();
        Sessions.Dispose();
    }
}
