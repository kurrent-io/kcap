using System.Collections.Frozen;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.Client;
using Capacitor.Remote.Models;

namespace Capacitor.Cli.Ide;

/// <param name="Queue">The server's queue for each agent, by its normalized id.</param>
/// <param name="Held">The messages held for each agent's owner, by its normalized id.</param>
internal sealed record AgentMessagesSnapshot(
    IReadOnlyDictionary<string, IReadOnlyList<QueuedInputItem>> Queue,
    IReadOnlyDictionary<string, HeldList> Held) {
    public static readonly AgentMessagesSnapshot Empty = new(
        FrozenDictionary<string, IReadOnlyList<QueuedInputItem>>.Empty,
        FrozenDictionary<string, HeldList>.Empty);
}

/// <summary>An agent's held messages and the viewer's access they were read under. The server lists an owner more than a
/// sender, so the list is shown only on an entry whose access is still the same.</summary>
internal sealed record HeldList(AgentAccess ReadUnder, IReadOnlyList<ListedHeldMessageDto> Messages);

/// <summary>What waits to reach each shown agent: the server's queue, which it pushes for a session joined, and the
/// messages held for an owner's approval. Held messages are read for every shown agent, since the server lists them only
/// to the owner and each message's sender and answers anyone else with none; again for any agent the server says
/// changed; and again, unshown until then, when the viewer's access to an agent changes. The queue is published only for
/// sessions whose join stands. What was read for an agent no longer shown is dropped with it, and everything read under
/// one connection is dropped when it ends or another account signs in.</summary>
internal sealed class AgentMessages : IDisposable {
    readonly Lock _lock = new();
    readonly IHeldMessagesApi _api;
    readonly BehaviorSubject<AgentMessagesSnapshot> _changes = new(AgentMessagesSnapshot.Empty);
    readonly CompositeDisposable _feeds = [];
    readonly CancellationTokenSource _lifetime = new();
    readonly LaneAccount _account = new();
    readonly Dictionary<string, IReadOnlyList<QueuedInputItem>> _bySession = new(StringComparer.Ordinal);
    readonly Dictionary<string, HeldList> _held = new(StringComparer.Ordinal);
    readonly Dictionary<string, (long Read, AgentAccess Access)> _reads = new(StringComparer.Ordinal);
    IReadOnlySet<string> _established = FrozenSet<string>.Empty;
    IReadOnlyDictionary<string, string> _sessionAgents = FrozenDictionary<string, string>.Empty;
    IReadOnlyDictionary<string, AgentAccess> _watched = FrozenDictionary<string, AgentAccess>.Empty;
    bool _connected;
    long _read;
    bool _disposed;

    public AgentMessages(
            IObservable<PendingInputUpdate> queues, IObservable<string> heldChanged, IObservable<ServerLaneStatus> lane,
            IObservable<IReadOnlyDictionary<string, string>> sessionAgents, IObservable<IReadOnlyDictionary<string, AgentAccess>> watched,
            IObservable<IReadOnlySet<string>> established, IHeldMessagesApi api) {
        _api = api;
        _feeds.Add(established.Subscribe(OnEstablished));
        _feeds.Add(lane.Subscribe(OnLane));
        _feeds.Add(sessionAgents.Subscribe(OnSessionAgents));
        _feeds.Add(queues.Subscribe(OnQueue));
        _feeds.Add(watched.Subscribe(OnWatched));
        _feeds.Add(heldChanged.Subscribe(agentId => {
            if (AgentIds.Normalize(agentId) is { } id) Refresh(id);
        }));
    }

    public IObservable<AgentMessagesSnapshot> Changes => _changes.AsObservable();

    /// <summary>Reads the agent's held messages again, if it is shown.</summary>
    public void Refresh(string agentId) {
        long read;
        lock (_lock) {
            if (Register(agentId) is not { } registered) return;

            read = registered;
        }

        _ = ReadAsync(agentId, read);
    }

    /// <summary>Makes a new read the only one whose answer is kept, under the access the agent is shown with now.</summary>
    long? Register(string agentId) {
        if (_disposed || !_connected || !_watched.TryGetValue(agentId, out var access)) return null;

        var read = ++_read;
        _reads[agentId] = (read, access);
        return read;
    }

    async Task ReadAsync(string agentId, long read) {
        HeldMessagesRead result;
        try {
            result = await _api.ListAsync(agentId, _lifetime.Token).ConfigureAwait(false);
        } catch (OperationCanceledException) {
            return;
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: held messages read failed: {ex.Message}");
            return;
        }

        lock (_lock) {
            if (_disposed || !_reads.TryGetValue(agentId, out var latest) || latest.Read != read || result.Messages is not { } messages) return;

            _reads.Remove(agentId);
            if (messages.Count == 0) _held.Remove(agentId);
            else _held[agentId] = new(latest.Access, messages);
            Publish();
        }
    }

    /// <summary>Shows what a decision settled until the list read again lands, so a later subscriber is not offered a
    /// decision already made: the state the server confirmed, or, for a message the server says was already decided in a
    /// way it does not say, no message at all.</summary>
    public void Decided(string agentId, Guid dispatchId, HeldMessageDecisionOutcome outcome) {
        long read;
        lock (_lock) {
            if (_disposed) return;

            if (_held.TryGetValue(agentId, out var held)) {
                IReadOnlyList<ListedHeldMessageDto>? messages = outcome.Kind switch {
                    HeldMessageDecisionKind.Decided when outcome.State is { } state =>
                        [.. held.Messages.Select(message => message.DispatchId == dispatchId ? message with { State = state } : message)],
                    HeldMessageDecisionKind.AlreadyDecided => [.. held.Messages.Where(message => message.DispatchId != dispatchId)],
                    _ => null,
                };
                if (messages is not null) {
                    if (messages.Count == 0) _held.Remove(agentId);
                    else _held[agentId] = held with { Messages = messages };
                    Publish();
                }
            }

            // Registered under the same lock, so a read begun before the decision cannot put back what it replaced.
            if (Register(agentId) is not { } registered) {
                _reads.Remove(agentId);
                return;
            }

            read = registered;
        }

        _ = ReadAsync(agentId, read);
    }

    void OnLane(ServerLaneStatus status) {
        IReadOnlyCollection<string> watched;
        lock (_lock) {
            if (_disposed) return;

            var connected = status.State == ServerLaneState.Connected;
            var switched = _account.SwitchedBy(status);
            if (connected == _connected && !switched) return;

            _connected = connected;
            _bySession.Clear();
            _held.Clear();
            _reads.Clear();
            Publish();
            if (!connected) return;

            watched = [.. _watched.Keys];
        }

        foreach (var agent in watched) Refresh(agent);
    }

    void OnSessionAgents(IReadOnlyDictionary<string, string> sessionAgents) {
        lock (_lock) {
            if (_disposed) return;

            _sessionAgents = sessionAgents;
            Publish();
        }
    }

    void OnEstablished(IReadOnlySet<string> established) {
        lock (_lock) {
            if (_disposed) return;

            // A join's queue arrives before its grant is announced, so only a grant withdrawn retires one.
            var withdrawn = _established.Where(session => !established.Contains(session)).ToList();
            _established = established;
            foreach (var session in withdrawn) _bySession.Remove(session);
            Publish();
        }
    }

    void OnQueue(PendingInputUpdate update) {
        lock (_lock) {
            if (_disposed || !_connected) return;
            // A push can land after its agent stopped being shown, while the join is still being let go.
            if (AgentOf(update.SessionId) is { } agent && !_watched.ContainsKey(agent)) return;

            if (update.Items.Count == 0) _bySession.Remove(update.SessionId);
            else _bySession[update.SessionId] = update.Items;
            Publish();
        }
    }

    void OnWatched(IReadOnlyDictionary<string, AgentAccess> watched) {
        List<string> stale;
        lock (_lock) {
            if (_disposed) return;

            var previous = _watched;
            _watched = watched;
            stale = [.. watched.Where(agent => !previous.TryGetValue(agent.Key, out var access) || access != agent.Value).Select(agent => agent.Key)];
            var gone = previous.Keys.Where(agent => !watched.ContainsKey(agent)).ToList();

            var changed = false;
            foreach (var agent in gone.Concat(stale)) {
                changed |= _held.Remove(agent);
                _reads.Remove(agent);
            }
            foreach (var session in _bySession.Keys.Where(session => AgentOf(session) is { } agent && gone.Contains(agent)).ToList())
                changed |= _bySession.Remove(session);
            if (changed) Publish();
        }

        foreach (var agent in stale) Refresh(agent);
    }

    string? AgentOf(string session) => _sessionAgents.TryGetValue(session, out var agent) ? AgentIds.Normalize(agent) : null;

    void Publish() {
        var queue = new Dictionary<string, IReadOnlyList<QueuedInputItem>>(StringComparer.Ordinal);
        foreach (var (session, items) in _bySession) {
            if (_established.Contains(session) && AgentOf(session) is { } id && _watched.ContainsKey(id))
                queue[id] = items;
        }

        _changes.OnNext(new(queue.ToFrozenDictionary(StringComparer.Ordinal), _held.ToFrozenDictionary(StringComparer.Ordinal)));
    }

    public void Dispose() {
        lock (_lock) {
            if (_disposed) return;

            _disposed = true;
        }

        _feeds.Dispose();
        _lifetime.Cancel();
        _lifetime.Dispose();
        _changes.OnCompleted();
        _changes.Dispose();
    }
}
