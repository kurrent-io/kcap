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
    IReadOnlyDictionary<string, IReadOnlyList<ListedHeldMessageDto>> Held) {
    public static readonly AgentMessagesSnapshot Empty = new(
        FrozenDictionary<string, IReadOnlyList<QueuedInputItem>>.Empty,
        FrozenDictionary<string, IReadOnlyList<ListedHeldMessageDto>>.Empty);
}

/// <summary>What waits to reach each shown agent: the server's queue, which it pushes for a session joined, and the
/// messages held for an owner's approval. Held messages are read for every shown agent, since the server lists them only
/// to the owner and each message's sender and answers anyone else with none; again for any agent the server says
/// changed; and again, unshown until then, when the viewer's access to an agent changes. What was read for an agent no
/// longer shown is dropped with it, and everything read under one connection is dropped when it ends or another
/// account signs in.</summary>
internal sealed class AgentMessages : IDisposable {
    readonly Lock _lock = new();
    readonly IHeldMessagesApi _api;
    readonly BehaviorSubject<AgentMessagesSnapshot> _changes = new(AgentMessagesSnapshot.Empty);
    readonly CompositeDisposable _feeds = [];
    readonly CancellationTokenSource _lifetime = new();
    readonly LaneAccount _account = new();
    readonly Dictionary<string, IReadOnlyList<QueuedInputItem>> _bySession = new(StringComparer.Ordinal);
    readonly Dictionary<string, IReadOnlyList<ListedHeldMessageDto>> _held = new(StringComparer.Ordinal);
    readonly Dictionary<string, long> _reads = new(StringComparer.Ordinal);
    IReadOnlyDictionary<string, string> _sessionAgents = FrozenDictionary<string, string>.Empty;
    IReadOnlyDictionary<string, AgentAccess> _watched = FrozenDictionary<string, AgentAccess>.Empty;
    bool _connected;
    long _read;
    bool _disposed;

    public AgentMessages(
            IObservable<PendingInputUpdate> queues, IObservable<string> heldChanged, IObservable<ServerLaneStatus> lane,
            IObservable<IReadOnlyDictionary<string, string>> sessionAgents, IObservable<IReadOnlyDictionary<string, AgentAccess>> watched,
            IHeldMessagesApi api) {
        _api = api;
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
            if (_disposed || !_connected || !_watched.ContainsKey(agentId)) return;

            read = ++_read;
            _reads[agentId] = read;
        }

        _ = ReadAsync(agentId, read);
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
            if (_disposed || !_reads.TryGetValue(agentId, out var latest) || latest != read || result.Messages is not { } messages) return;

            _reads.Remove(agentId);
            if (messages.Count == 0) _held.Remove(agentId);
            else _held[agentId] = messages;
            Publish();
        }
    }

    /// <summary>Shows the state the server confirmed for a decision, if it confirmed one, until the list read again lands,
    /// so a later subscriber is not offered a decision already made.</summary>
    public void Decided(string agentId, Guid dispatchId, string? state) {
        lock (_lock) {
            if (_disposed) return;

            if (state is not null && _held.TryGetValue(agentId, out var messages)) {
                _held[agentId] = [.. messages.Select(message => message.DispatchId == dispatchId ? message with { State = state } : message)];
                Publish();
            }
        }

        Refresh(agentId);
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

    void OnQueue(PendingInputUpdate update) {
        lock (_lock) {
            if (_disposed || !_connected) return;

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
        foreach (var (session, items) in _bySession)
            if (AgentOf(session) is { } id && _watched.ContainsKey(id))
                queue[id] = items;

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
