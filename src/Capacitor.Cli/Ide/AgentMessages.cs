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
/// messages held for an owner's approval, which it lists only to the owner and the sender. Held messages are read for
/// the agents the viewer owns, and again for any agent the server says changed. Everything read under one connection is
/// dropped when it ends or another account signs in.</summary>
internal sealed class AgentMessages : IDisposable {
    readonly Lock _lock = new();
    readonly IHeldMessagesApi _api;
    readonly Func<string, bool> _viewerOwns;
    readonly BehaviorSubject<AgentMessagesSnapshot> _changes = new(AgentMessagesSnapshot.Empty);
    readonly CompositeDisposable _feeds = [];
    readonly CancellationTokenSource _lifetime = new();
    readonly LaneAccount _account = new();
    readonly Dictionary<string, IReadOnlyList<QueuedInputItem>> _bySession = new(StringComparer.Ordinal);
    readonly Dictionary<string, IReadOnlyList<ListedHeldMessageDto>> _held = new(StringComparer.Ordinal);
    readonly Dictionary<string, long> _reads = new(StringComparer.Ordinal);
    IReadOnlyDictionary<string, string> _sessionAgents = FrozenDictionary<string, string>.Empty;
    IReadOnlySet<string> _watched = FrozenSet<string>.Empty;
    bool _connected;
    long _read;
    bool _disposed;

    public AgentMessages(
            IObservable<PendingInputUpdate> queues, IObservable<string> heldChanged, IObservable<ServerLaneStatus> lane,
            IObservable<IReadOnlyDictionary<string, string>> sessionAgents, IObservable<IReadOnlySet<string>> watched,
            Func<string, bool> viewerOwns, IHeldMessagesApi api) {
        _api = api;
        _viewerOwns = viewerOwns;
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
            if (_disposed || !_connected || !_watched.Contains(agentId)) return;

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

    void OnLane(ServerLaneStatus status) {
        IReadOnlySet<string> watched;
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

            watched = _watched;
        }

        foreach (var agent in watched.Where(_viewerOwns)) Refresh(agent);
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

    void OnWatched(IReadOnlySet<string> watched) {
        List<string> added;
        lock (_lock) {
            if (_disposed) return;

            added = [.. watched.Where(agent => !_watched.Contains(agent))];
            _watched = watched;
            var gone = _held.Keys.Where(agent => !watched.Contains(agent)).ToList();
            foreach (var agent in gone) _held.Remove(agent);
            if (gone.Count > 0) Publish();
        }

        foreach (var agent in added.Where(_viewerOwns)) Refresh(agent);
    }

    void Publish() {
        var queue = new Dictionary<string, IReadOnlyList<QueuedInputItem>>(StringComparer.Ordinal);
        foreach (var (session, items) in _bySession)
            if (_sessionAgents.TryGetValue(session, out var agent) && AgentIds.Normalize(agent) is { } id)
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
