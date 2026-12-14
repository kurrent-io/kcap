using System.Reactive.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Client;
using Capacitor.Remote.Models;

namespace Capacitor.Cli.Ide;

/// <summary>Presses a key in a local agent's terminal; null once written, or why not.</summary>
internal delegate Task<string?> LocalKeyPress(string agentId, byte[] key, CancellationToken ct);

/// <summary>
/// Stops, dismisses, renames and messages the agents the agents stream shows, each on the lane that lists the entry
/// shown: this machine's daemon, or the server, which reaches the daemon running it.
/// </summary>
internal sealed class AgentControlHost {
    const string DaemonUnreachable = "daemon_unreachable";
    const string Unconfirmed       = "unconfirmed";
    const string Unsupported       = "unsupported";

    /// <summary>The daemon capability for its send frame.</summary>
    const string DaemonInputCapability = "input/1";

    static readonly byte[] Escape = [0x1b];

    /// <summary>How each vendor that compacts is told to: a message it reads as its own command. Another harness may
    /// need another way.</summary>
    static readonly Dictionary<string, string> CompactCommands = new(StringComparer.OrdinalIgnoreCase) {
        ["claude"] = "/compact",
        ["codex"]  = "/compact",
    };

    /// <summary>The vendors <c>agents/compact</c> takes, as <c>initialize</c> lists them.</summary>
    public static string[] CompactVendors { get; } = [.. CompactCommands.Keys.Order(StringComparer.Ordinal)];

    readonly IdeHost _host;
    readonly ILocalControlOps _ops;
    readonly IServerLane _lane;
    readonly IRemoteAgentsService _remoteAgents;
    readonly IObservable<AttachStatus> _daemon;
    readonly LocalKeyPress _pressLocally;

    public AgentControlHost(
            IdeHost host, ILocalControlOps ops, IServerLane lane, IRemoteAgentsService remoteAgents, IObservable<AttachStatus> daemon,
            LocalKeyPress pressLocally) {
        _host = host;
        _ops = ops;
        _lane = lane;
        _remoteAgents = remoteAgents;
        _daemon = daemon;
        _pressLocally = pressLocally;
    }

    public void Attach(IdeRpcLoop loop) {
        loop.Handle("agents/stop", StopAsync);
        loop.Handle("agents/dismiss", DismissAsync);
        loop.Handle("agents/rename", RenameAsync);
        loop.Handle("agents/send", SendAsync);
        loop.Handle("agents/cancel_turn", CancelTurnAsync);
        loop.Handle("agents/compact", CompactAsync);
    }

    async Task<JsonNode?> SendAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.SendAgentParams);
        if (string.IsNullOrWhiteSpace(request.Text)) throw IdeHost.InvalidParams("text is required");
        if (Encoding.UTF8.GetByteCount(request.Text) > InputWire.MaxTextBytes) throw Refused("too_large");

        var (row, failedLaunch) = Target(request.AgentId);
        if (failedLaunch) throw Refused("not_running");

        return Result(await SendTextAsync(row, request.Text, ct));
    }

    async Task<JsonNode?> CompactAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.CompactAgentParams);
        var (row, failedLaunch) = Target(request.AgentId);
        if (failedLaunch) throw Refused("not_running");
        if (!CompactCommands.TryGetValue(row.Vendor, out var command)) throw Refused(Unsupported);

        return Result(await SendTextAsync(row, command, ct));
    }

    async Task<JsonNode?> CancelTurnAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.CancelTurnParams);
        var (row, failedLaunch) = Target(request.AgentId);
        if (failedLaunch || !TakesInput(row.Status)) throw Refused("not_running");

        if (row is { Origin: AgentOrigin.Local, IsAttached: false }) {
            // Only a terminal takes the key; the daemon's send frame carries text alone.
            if (!HostedHarnessCatalog.ShowsTerminal(row.HasTerminal, row.Vendor)) throw Refused(Unsupported);

            return await _pressLocally(row.Id, Escape, ct) is { } refusal ? throw Refused(refusal) : Done("requested");
        }

        // The server presses the key in a hosted agent's terminal, or has an attached agent's mod stop its turn.
        if (row.IsAttached ? row is { Origin: AgentOrigin.Remote, ModInterrupts: false } : !HostedHarnessCatalog.ShowsTerminal(null, row.Vendor))
            throw Refused(Unsupported);

        var outcome = await _lane.SendSpecialKeyAsync(row.Id, SpecialKeys.Escape, ct);
        return outcome.Result == HubCallResult.Ok ? Done("requested") : throw HubRefused(outcome);
    }

    /// <summary>On this machine the daemon types the text in; the server reaches an agent another machine runs, and every
    /// attached session, which the daemon steers rather than hosts.</summary>
    async Task<AgentControlResult> SendTextAsync(AgentRow row, string text, CancellationToken ct) {
        if (!TakesInput(row.Status)) throw Refused("not_running");

        if (row is { Origin: AgentOrigin.Local, IsAttached: false }) {
            if ((await _daemon.FirstAsync()).Capabilities?.Contains(DaemonInputCapability) != true) throw Refused(Unsupported);

            SendTextResult result;
            try {
                result = await _ops.SendTextAsync(row.Id, text, ct);
            } catch (LocalControlOpsException ex) {
                throw Refused(ex.Reason == DaemonUnreachable ? DaemonUnreachable : Unconfirmed, ex.Message);
            }

            if (result.Ok) return new(result.Outcome == SendTextOutcomes.Stopped ? "stopped" : "delivered");

            throw result.Reason switch {
                SendTextReasons.Transport     => Refused(Unconfirmed, result.Error),
                SendTextReasons.ProtectedKind => Refused("protected", result.Error),
                SendTextReasons.QueueFull     => Refused("queue_full", result.Error),
                SendTextReasons.TooLarge      => Refused("too_large", result.Error),
                SendTextReasons.NoSuchAgent or SendTextReasons.NotRunning or SendTextReasons.ReaperClaimed
                    or SendTextReasons.ReaperClaimedLate => Refused("not_running", result.Error),
                _ => Refused("failed", result.Error ?? result.Reason),
            };
        }

        var (outcome, receipt) = await _lane.SendUserInputWithReceiptAsync(row.Id, text, ct);
        if (outcome.Result != HubCallResult.Ok) throw HubRefused(outcome);

        return receipt?.Outcome switch {
            "held"    => new("held", DispatchId: receipt.DispatchId),
            // A flow participant takes input only from its flow, and the server drops the text.
            "dropped" => throw Refused("flow_participant"),
            _         => new("sent"),
        };
    }

    /// <summary>A hub call that failed may have reached the agent before the reply was lost.</summary>
    static IdeRpcException HubRefused(HubCallOutcome outcome) => outcome.Result switch {
        HubCallResult.NotConnected => Refused("not_connected"),
        HubCallResult.Denied       => Refused(WireTokens.IsQuestionPending(outcome.Reason) ? "question_pending" : "denied", outcome.Reason),
        _                          => Refused(Unconfirmed, outcome.Reason),
    };

    /// <summary>An agent that is starting or resuming has nothing to type into yet.</summary>
    static bool TakesInput(string status) => status is "Running" or "Idle";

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
    /// session only lets go of the terminal, so it is not. A remote row is always kind <c>agent</c>, and says what it was
    /// launched as in its launch kind.</summary>
    static bool IsProtected(AgentRow row) =>
        row.Kind is not ("agent" or AgentKinds.Attached) || row.LaunchKind is not (null or "Default");

    static JsonNode Done(string outcome) => Result(new AgentControlResult(outcome));

    static JsonNode Result(AgentControlResult result) =>
        JsonSerializer.SerializeToNode(result, IdeJsonContext.Default.AgentControlResult)!;

    static JsonNode Renamed(string title) =>
        JsonSerializer.SerializeToNode(new AgentControlResult("renamed", title), IdeJsonContext.Default.AgentControlResult)!;

    void RequireInitialized() {
        if (!_host.IsInitialized) throw new IdeRpcException(IdeErrorCodes.NotInitialized, "not_initialized");
    }

    static IdeRpcException Refused(string code, string? reason = null) =>
        new(IdeErrorCodes.ControlRefused, "control_refused",
            JsonSerializer.SerializeToNode(new ControlRefusal(code, reason), IdeJsonContext.Default.ControlRefusal));
}
