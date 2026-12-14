using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Client;

namespace Capacitor.Cli.Ide;

/// <summary>
/// Stops, dismisses and renames the agents the agents stream shows, each on the lane that lists the entry shown: this
/// machine's daemon, or the server, which reaches the daemon running it.
/// </summary>
internal sealed class AgentControlHost {
    const string DaemonUnreachable = "daemon_unreachable";
    const string Unconfirmed       = "unconfirmed";

    readonly IdeHost _host;
    readonly ILocalControlOps _ops;
    readonly IServerLane _lane;
    readonly IRemoteAgentsService _remoteAgents;

    public AgentControlHost(IdeHost host, ILocalControlOps ops, IServerLane lane, IRemoteAgentsService remoteAgents) {
        _host = host;
        _ops = ops;
        _lane = lane;
        _remoteAgents = remoteAgents;
    }

    public void Attach(IdeRpcLoop loop) {
        loop.Handle("agents/stop", StopAsync);
        loop.Handle("agents/dismiss", DismissAsync);
        loop.Handle("agents/rename", RenameAsync);
    }

    async Task<JsonNode?> StopAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.StopAgentParams);
        var (row, failedLaunch) = Target(request.AgentId);
        if (failedLaunch || !IsRunning(row.Status)) throw Refused("not_running");
        // A review or a flow participant ends work someone else is waiting on, so the client says it means it.
        if (IsProtected(row) && request.Force != true) throw Refused("protected");

        return row.Origin switch {
            AgentOrigin.Local  => Done(await StopLocallyAsync(row.Id, request.Force == true, ct)),
            AgentOrigin.Remote => Done(await StopRemotelyAsync(row.Id, ct)),
            _                  => throw Refused("not_listed"),
        };
    }

    async Task<JsonNode?> DismissAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.DismissAgentParams);
        var (row, failedLaunch) = Target(request.AgentId);
        if (failedLaunch) return _host.DismissFailedLaunch(row.Id) ? Done("dismissed") : throw Refused("agent_not_found");
        if (IsRunning(row.Status)) throw Refused("running");
        if (row.Origin != AgentOrigin.Local) throw Refused("not_dismissable");
        // Only an interrupted agent is a record the daemon keeps to resume; one that finished is still in its table, where a
        // stop runs as on a live agent, and the daemon drops it itself.
        if (row.Status != "Interrupted") throw Refused("ending");
        // Discarding a review or a flow participant left interrupted gives up the run it could resume.
        if (IsProtected(row) && request.Force != true) throw Refused("protected");

        // The daemon discards an agent it no longer runs through its stop.
        await StopLocallyAsync(row.Id, request.Force == true, ct);
        return Done("dismissed");
    }

    async Task<JsonNode?> RenameAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.RenameAgentParams);
        if (RenameWire.NormalizeTitle(request.Title) is not { } title) throw IdeHost.InvalidParams("title is required");

        var (row, failedLaunch) = Target(request.AgentId);
        if (failedLaunch) throw Refused(SessionRenameReasons.NoSession);

        switch (row.Origin) {
            case AgentOrigin.Local: {
                // The daemon renames as its own account, so it refuses one the client is not signed in as.
                var viewer = (await _lane.Status.FirstAsync()).Subject;
                var ack = await _ops.RenameSessionAsync(new SessionRenameDto(row.Id, title, viewer), ct);
                if (ack.Ok) return Renamed(ack.Title ?? title);

                // The daemon finishes a rename whatever happens to the caller's connection, so a lost reply may have applied.
                throw RenameRefused(ack.Reason == SessionRenameReasons.Transport ? Unconfirmed : ack.Reason);
            }
            case AgentOrigin.Remote: {
                if (SessionRowMapping.SessionId(row) is not { } session) throw Refused(SessionRenameReasons.NoSession);

                var result = await _remoteAgents.RenameAsync(row.Id, session, title, ct);
                return result.Applied ? Renamed(result.Title ?? title) : throw RenameRefused(result.Reason);
            }
            default:
                throw Refused("not_listed");
        }
    }

    /// <summary>A title service error can come after the write took effect, so it says the rename may have applied.</summary>
    static IdeRpcException RenameRefused(string? reason) =>
        Refused(reason == SessionRenameReasons.ServerError ? Unconfirmed : reason ?? SessionRenameReasons.Refused);

    async Task<string> StopLocallyAsync(string agentId, bool force, CancellationToken ct) {
        StopAgentResult result;
        try {
            result = await _ops.StopAgentAsync(agentId, force, ct);
        } catch (LocalControlOpsException ex) {
            throw Refused(ex.Reason == DaemonUnreachable ? DaemonUnreachable : "failed", ex.Message);
        }

        return result.Status switch {
            "stopped" => "stopped",
            "skipped" => throw Refused("declined", result.Error),
            _         => throw Refused("failed", result.Error),
        };
    }

    async Task<string> StopRemotelyAsync(string agentId, CancellationToken ct) {
        var outcome = await _lane.RequestStopAgentAsync(agentId, ct);
        return outcome.Result switch {
            // The server takes the stop to the daemon running the agent; the entry ends when that daemon reports it.
            HubCallResult.Ok           => "requested",
            HubCallResult.NotConnected => throw Refused("not_connected"),
            HubCallResult.Denied       => throw Refused("denied", outcome.Reason),
            _                          => throw Refused("failed", outcome.Reason),
        };
    }

    (AgentRow Row, bool FailedLaunch) Target(string? agentId) {
        if (string.IsNullOrWhiteSpace(agentId)) throw IdeHost.InvalidParams("agent_id is required");

        return _host.Shown(agentId) ?? throw Refused("agent_not_found");
    }

    static bool IsRunning(string status) => status is "Starting" or "Running" or "Idle" or "Resuming";

    /// <summary>Any kind but a plain agent is protected, one this build does not know included. Stopping an attached
    /// session only lets go of the terminal, so it is not.</summary>
    /// <summary>A remote row is always kind <c>agent</c>, and says what it was launched as in its launch kind.</summary>
    static bool IsProtected(AgentRow row) =>
        row.Kind is not ("agent" or AgentKinds.Attached) || row.LaunchKind is not (null or "Default");

    static JsonNode Done(string outcome) =>
        JsonSerializer.SerializeToNode(new AgentControlResult(outcome), IdeJsonContext.Default.AgentControlResult)!;

    static JsonNode Renamed(string title) =>
        JsonSerializer.SerializeToNode(new AgentControlResult("renamed", title), IdeJsonContext.Default.AgentControlResult)!;

    void RequireInitialized() {
        if (!_host.IsInitialized) throw new IdeRpcException(IdeErrorCodes.NotInitialized, "not_initialized");
    }

    static IdeRpcException Refused(string code, string? reason = null) =>
        new(IdeErrorCodes.ControlRefused, "control_refused",
            JsonSerializer.SerializeToNode(new ControlRefusal(code, reason), IdeJsonContext.Default.ControlRefusal));
}
