using System.Reactive.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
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

    /// <summary>The text the server reads as a request to compact, which it hands a daemon that compacts as one.</summary>
    const string ServerCompactCommand = "/compact";

    static readonly byte[] Escape = [0x1b];

    readonly IdeHost _host;
    readonly ILocalControlOps _ops;
    readonly IServerLane _lane;
    readonly IRemoteAgentsService _remoteAgents;
    readonly IObservable<AttachStatus> _daemon;
    readonly LocalKeyPress _pressLocally;
    readonly IHeldMessagesApi _held;
    readonly Action<string, Guid, HeldMessageDecisionOutcome> _decided;
    readonly AgentLookup _lookup;

    /// <param name="decided">Takes what the server answered a decision on a held message, and reads the agent's held
    /// messages again.</param>
    /// <param name="lookup">Asks the daemon running an agent which commands and files it has.</param>
    public AgentControlHost(
            IdeHost host, ILocalControlOps ops, IServerLane lane, IRemoteAgentsService remoteAgents, IObservable<AttachStatus> daemon,
            LocalKeyPress pressLocally, IHeldMessagesApi held, Action<string, Guid, HeldMessageDecisionOutcome> decided,
            AgentLookup lookup) {
        _host = host;
        _ops = ops;
        _lane = lane;
        _remoteAgents = remoteAgents;
        _daemon = daemon;
        _pressLocally = pressLocally;
        _held = held;
        _decided = decided;
        _lookup = lookup;
    }

    public void Attach(IdeRpcLoop loop) {
        loop.Handle("agents/stop", StopAsync);
        loop.Handle("agents/dismiss", DismissAsync);
        loop.Handle("agents/rename", RenameAsync);
        loop.Handle("agents/send", SendAsync);
        loop.HandleAside("agents/commands", CommandsAsync);
        loop.HandleAside("agents/files", FilesAsync);
        loop.Handle("agents/cancel_turn", CancelTurnAsync);
        loop.Handle("agents/compact", CompactAsync);
        loop.Handle("agents/discard_queued", DiscardQueuedAsync);
        loop.Handle("agents/decide_held", DecideHeldAsync);
    }

    async Task<JsonNode?> DiscardQueuedAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.DiscardQueuedParams);
        if (request.DispatchId is not { } dispatchId || dispatchId == Guid.Empty) throw IdeHost.InvalidParams("dispatch_id is required");

        var (row, failedLaunch) = Target(request.AgentId);
        if (failedLaunch) throw Refused("not_running");

        var outcome = await _lane.DiscardQueuedInputAsync(SessionRowMapping.AgentId(row), dispatchId, ct);
        if (outcome.Result == HubCallResult.Ok) return Done("discarded");
        throw QueuedInputDiscard.IsAlreadyTaken(outcome) ? Refused("already_taken", outcome.Reason) : HubRefused(outcome);
    }

    async Task<JsonNode?> DecideHeldAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.DecideHeldParams);
        if (request.DispatchId is not { } dispatchId || dispatchId == Guid.Empty) throw IdeHost.InvalidParams("dispatch_id is required");
        if (!HeldMessageDecisionExtensions.TryParse(request.Decision, out var decision))
            throw IdeHost.InvalidParams("decision must be approve, reject or withdraw");

        var (row, failedLaunch) = Target(request.AgentId);
        if (failedLaunch) throw Refused("not_running");

        var agentId = SessionRowMapping.AgentId(row);
        // Only the owner approves or rejects and only a sender withdraws; whether this viewer sent the message is the
        // server's to check, so its refusal of a withdrawal names the sender.
        var withdraw = decision == HeldMessageDecision.Withdraw;
        var owner = _host.ViewerOwns(agentId);
        if (!withdraw && !owner) throw Refused("not_owner");
        if (withdraw && owner) throw Refused("not_sender");

        var outcome = await _held.DecideAsync(agentId, dispatchId, decision, ct);
        _decided(agentId, dispatchId, outcome);

        return outcome.Kind switch {
            HeldMessageDecisionKind.Decided         => Done(outcome.State ?? "decided"),
            HeldMessageDecisionKind.AlreadyDecided  => throw Refused("already_decided"),
            HeldMessageDecisionKind.QuestionPending => throw Refused("question_pending", outcome.Message),
            HeldMessageDecisionKind.NotFound        => throw Refused("not_found"),
            HeldMessageDecisionKind.NotOwner        => throw Refused(withdraw ? "not_sender" : "not_owner"),
            HeldMessageDecisionKind.Unauthorized    => throw Refused("not_signed_in"),
            _                                       => throw Refused("server_unreachable"),
        };
    }

    async Task<JsonNode?> SendAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.SendAgentParams);
        if ((request.Text is null ? 0 : 1) + (request.Message is null ? 0 : 1) + (request.Shell is null ? 0 : 1) != 1)
            throw IdeHost.InvalidParams("send one of text, message or shell");
        if (request.Message is { } message) MessageSpelling.Read(message);
        else if (string.IsNullOrWhiteSpace(request.Text ?? request.Shell)) throw IdeHost.InvalidParams("there is nothing to send");

        var (row, failedLaunch) = Target(request.AgentId);
        if (failedLaunch) throw Refused("not_running");
        if (request.Shell is not null && AgentTakesMapping.Shell(row) is { Ok: false } shell) throw Refused(Unsupported, shell.Reason);

        var text = request.Text ?? (request.Shell is { } command ? MessageSpelling.WriteShell(command) : await WriteAsync(request.Message!, row, ct));
        if (Encoding.UTF8.GetByteCount(text) > InputWire.MaxTextBytes) throw Refused("too_large");
        // A quit typed into a review or a flow participant ends it, which only a forced stop may.
        if (IsProtected(row) && InputWire.IsQuitCommand(text)) throw Refused("protected", "Stop it with force instead.");

        return Result(await SendTextAsync(row, text, ct));
    }

    async Task<string> WriteAsync(MessagePiece[] message, AgentRow row, CancellationToken ct) {
        if (!MessageSpelling.NeedsCommands(message, row.Vendor)) return MessageSpelling.Write(message, row.Vendor, []);

        var reply = await CommandsOfAsync(row, ct, [.. MessageSpelling.CommandsIn(message)]);
        return AgentLookup.Unwritable(reply) is { } reason ? throw Refused(reason) : MessageSpelling.Write(message, row.Vendor, reply.Commands);
    }

    async Task<JsonNode?> CommandsAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.AgentCommandsParams);
        var (row, _) = Target(request.AgentId);

        return JsonSerializer.SerializeToNode(AgentCommandsResult.From(await CommandsOfAsync(row, ct)), IdeJsonContext.Default.AgentCommandsResult);
    }

    /// <summary>What the daemon running the agent lists. Another computer's reported its list to the server, which is
    /// asked only for a name the report lacks. A terminal steered here that the daemon does not host is listed for its
    /// folder.</summary>
    /// <param name="expected">Names the list should hold. The daemon lists an agent's as it starts, so one added since is
    /// looked for again.</param>
    async Task<CommandsQueryReplyDto> CommandsOfAsync(AgentRow row, CancellationToken ct, string[]? expected = null) {
        var local = IsHere(row);
        HostedAgentCommand[] reported = [];
        if (!local && _remoteAgents.Agents.Lookup(row.Id) is { HasValue: true, Value.Commands: { } commands }) {
            reported = [.. commands.Items.Select(c => new HostedAgentCommand(c.Name, c.Description, c.ArgumentHint, c.BuiltIn))];
            if (reported.Length > 0 && (expected is null || expected.All(name => reported.Any(c => c.Name == name)))) return new(reported);
        }

        var reply = await _lookup.CommandsAsync(new CommandsQueryDto(row.Id, Expected: expected), local, ct);
        // What the agent reported still holds when its daemon cannot be asked for more.
        if (reported.Length > 0 && AgentLookup.Unwritable(reply) is not null) return new(reported);
        if (!local || reply.Reason != AgentLookupIpc.UnknownAgent || (row.WorktreePath ?? row.RepoPath) is not { Length: > 0 } directory) return reply;

        var byFolder = new CommandsQueryDto(
            Vendor: row.Vendor, Directory: directory, AccountId: row.AccountId, AccountDirectory: row.AccountDirectory, Expected: expected);
        return await _lookup.CommandsAsync(byFolder, local, ct);
    }

    async Task<JsonNode?> FilesAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.AgentFilesParams);
        if (request.Query is null) throw IdeHost.InvalidParams("query is required");
        var (row, failedLaunch) = Target(request.AgentId);
        if (failedLaunch) throw Refused("not_running");

        var local = IsHere(row);
        var found = await _lookup.FilesAsync(new FilesQueryDto(request.Query, row.Id), local, ct);
        if (local && found.Refusal == AgentLookupIpc.UnknownAgent && (row.WorktreePath ?? row.RepoPath) is { Length: > 0 } directory)
            found = await _lookup.FilesAsync(new FilesQueryDto(request.Query, Directory: directory), local, ct);

        return JsonSerializer.SerializeToNode(new AgentFilesResult(found.Paths, found.Refusal), IdeJsonContext.Default.AgentFilesResult);
    }

    async Task<JsonNode?> CompactAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.CompactAgentParams);
        var (row, failedLaunch) = Target(request.AgentId);
        if (failedLaunch || !TakesInput(row.Status)) throw Refused("not_running");
        // A steered session compacts in the terminal that steers it, which no lane here types into.
        if (row.IsAttached) throw Refused(Unsupported);

        if (row.Origin == AgentOrigin.Local) {
            await RequireDaemonAsync(InputWire.CompactCapability);
            var result = await _ops.CompactAsync(row.Id, ct);
            if (result.Ok) return Done("compacting");

            throw result.Reason switch {
                SendTextReasons.CompactionUnsupported => Refused(Unsupported, result.Error),
                SendTextReasons.PromptOpen            => Refused("prompt_open", result.Error),
                SendTextReasons.CompactionRunning     => Refused("compaction_running", result.Error),
                _                                     => DaemonSendRefused(result),
            };
        }

        return Result(await SendThroughServerAsync(row, ServerCompactCommand, ct));
    }

    async Task<JsonNode?> CancelTurnAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.CancelTurnParams);
        var (row, failedLaunch) = Target(request.AgentId);
        if (failedLaunch || !TakesInput(row.Status)) throw Refused("not_running");

        if (row is { Origin: AgentOrigin.Local, IsAttached: false }) {
            // Only a terminal takes the key; the daemon's send frame carries text alone.
            if (!HostedHarnessCatalog.ShowsTerminal(row.HasTerminal, row.Vendor)) throw Refused(Unsupported);
            await RequireDaemonAsync(null);

            return await _pressLocally(row.Id, Escape, ct) is { } refusal ? throw Refused(refusal) : Done("requested");
        }

        // The server presses the key in a hosted agent's terminal, or has an attached agent's mod stop its turn; only a
        // server row says whether the mod can.
        if (row.IsAttached ? row is not { Origin: AgentOrigin.Remote, ModInterrupts: true } : !HostedHarnessCatalog.ShowsTerminal(null, row.Vendor))
            throw Refused(Unsupported);

        var outcome = await _lane.SendSpecialKeyAsync(row.Id, SpecialKeys.Escape, ct);
        return outcome.Result == HubCallResult.Ok ? Done("requested") : throw HubRefused(outcome);
    }

    /// <summary>On this machine the daemon types the text in; the server reaches an agent another machine runs, and every
    /// attached session, which the daemon steers rather than hosts.</summary>
    async Task<AgentControlResult> SendTextAsync(AgentRow row, string text, CancellationToken ct) {
        if (!TakesInput(row.Status)) throw Refused("not_running");

        if (row is { Origin: AgentOrigin.Local, IsAttached: false }) {
            await RequireDaemonAsync(DaemonInputCapability);
            var result = await _ops.SendTextAsync(row.Id, text, ct);
            if (result.Ok) return new(result.Outcome == SendTextOutcomes.Stopped ? "stopped" : "delivered");

            throw DaemonSendRefused(result);
        }

        return await SendThroughServerAsync(row, text, ct);
    }

    async Task<AgentControlResult> SendThroughServerAsync(AgentRow row, string text, CancellationToken ct) {
        var (outcome, receipt) = await _lane.SendUserInputWithReceiptAsync(row.Id, text, ct);
        if (outcome.Result != HubCallResult.Ok) throw HubRefused(outcome);

        // A server without the receipt sends as one with it does, and does not say whether it held the text.
        return receipt?.Outcome switch {
            null      => new("accepted"),
            "dropped" => throw Refused("dropped", "The server took nothing: the agent takes no typed input, as a flow participant does."),
            var word  => new(word, DispatchId: receipt.DispatchId),
        };
    }

    /// <summary>The daemon is asked only once it is connected and says it takes the frame.</summary>
    async Task RequireDaemonAsync(string? capability) {
        var status = await _daemon.FirstAsync();
        if (status.State != AttachState.Connected) throw Refused(DaemonUnreachable, status.Reason);
        if (capability is not null && status.Capabilities?.Contains(capability) != true) throw Refused(Unsupported);
    }

    static IdeRpcException DaemonSendRefused(SendTextResult result) => result.Reason switch {
        SendTextReasons.Transport     => Refused(Unconfirmed, result.Error),
        SendTextReasons.ProtectedKind => Refused("protected", result.Error),
        SendTextReasons.QueueFull     => Refused("queue_full", result.Error),
        SendTextReasons.TooLarge      => Refused("too_large", result.Error),
        SendTextReasons.NoSuchAgent or SendTextReasons.NotRunning or SendTextReasons.ReaperClaimed
            or SendTextReasons.ReaperClaimedLate => Refused("not_running", result.Error),
        _ => Refused("failed", result.Error ?? result.Reason),
    };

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

    /// <summary>A launch still starting is this computer's: another's is listed as remote from the start.</summary>
    static bool IsHere(AgentRow row) => row.Origin is AgentOrigin.Local or AgentOrigin.Pending;

    static bool IsRunning(string status) => status is "Starting" or "Running" or "Idle" or "Resuming";

    /// <summary>Any kind but a plain agent is protected, one this build does not know included. Stopping an attached
    /// session only lets go of the terminal, so it is not. A remote row is always kind <c>agent</c>, and says what it was
    /// launched as in its launch kind.</summary>
    internal static bool IsProtected(AgentRow row) =>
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
