using Capacitor.Cli.Core.GroupChats;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>Answers the server's <c>SetAgentPosture</c>. A change the runtime cannot apply live answers
/// <c>relaunch_required</c> and leaves the posture as it was: the server relaunches the agent at the new one. A vendor
/// that does not enforce read-only relaunches into the same process, so its change is applied instead.</summary>
/// <param name="find">The live agent with the id, or null.</param>
/// <param name="applied">Records a live change where a resume will read it.</param>
/// <param name="enforcementOf">What the agent's runtime factory guarantees, or null when no factory serves its vendor.</param>
internal sealed class SetAgentPostureHandler(
        Func<string, AgentInstance?> find, Action<AgentInstance> applied, Func<AgentInstance, AgentPostureEnforcement?> enforcementOf) {
    public const string UnknownAgent   = "unknown_agent";
    public const string UnknownPosture = "unknown_posture";
    public const string AgentEnding    = "agent_ending";

    // Bounds the replay memory; a redelivery comes within seconds of the first delivery.
    const int RememberedCommands = 256;

    readonly Lock                                     _gate     = new();
    readonly Dictionary<string, AgentPostureResponse> _answered = new(StringComparer.Ordinal);
    readonly Queue<string>                            _order    = new();
    Task                                              _tail     = Task.CompletedTask;

    /// <summary>Commands run one at a time, in arrival order.</summary>
    public Task<AgentPostureResponse> HandleAsync(SetAgentPostureCommand command, CancellationToken ct) {
        lock (_gate) {
            var run = RunAfterAsync(_tail, command, ct);
            _tail = run;

            return run;
        }
    }

    async Task<AgentPostureResponse> RunAfterAsync(Task previous, SetAgentPostureCommand command, CancellationToken ct) {
        await Task.WhenAny(previous).WaitAsync(ct).ConfigureAwait(false);

        if (Answered(command.CommandId) is { } earlier) return earlier;

        var response = await DecideAsync(command, ct).ConfigureAwait(false);
        // Not cached: a refusal can be transient (the agent not yet registered, or on its way out), and the server retries
        // under the same id.
        if (response.Outcome != AgentPostureOutcomes.Refused) Remember(command.CommandId, response);

        return response;
    }

    async Task<AgentPostureResponse> DecideAsync(SetAgentPostureCommand command, CancellationToken ct) {
        if (find(command.AgentId) is not { } agent) return new(AgentPostureOutcomes.Refused, UnknownAgent);
        if (agent.IsCleanupStarted) return new(AgentPostureOutcomes.Refused, AgentEnding);
        if (!AgentPostureState.IsKnown(command.Posture)) return new(AgentPostureOutcomes.Refused, UnknownPosture);
        if (agent.Posture.Current == command.Posture) return new(AgentPostureOutcomes.Applied, null);

        var outcome = await agent.Runtime.SetPostureAsync(command.Posture, ct).ConfigureAwait(false);
        if (enforcementOf(agent) is { } enforcement) outcome = Settle(outcome, enforcement);
        if (outcome != AgentPostureOutcomes.Applied) return new(outcome, null);

        agent.Posture.TrySet(command.Posture);
        applied(agent);

        return new(AgentPostureOutcomes.Applied, null);
    }

    /// <summary>The runtime's answer, as the server should hear it under the vendor's <paramref name="enforcement"/>.</summary>
    internal static string Settle(string outcome, AgentPostureEnforcement enforcement) =>
        outcome == AgentPostureOutcomes.RelaunchRequired && !enforcement.EnforcesReadOnly ? AgentPostureOutcomes.Applied : outcome;

    AgentPostureResponse? Answered(string commandId) {
        lock (_gate) return _answered.TryGetValue(commandId, out var earlier) ? earlier : null;
    }

    void Remember(string commandId, AgentPostureResponse response) {
        lock (_gate) {
            if (!_answered.TryAdd(commandId, response)) return;

            _order.Enqueue(commandId);
            if (_order.Count > RememberedCommands) _answered.Remove(_order.Dequeue());
        }
    }
}
