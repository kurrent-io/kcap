using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// One workspace's view of the group its session hosts. Group id comes from the row's listed membership
/// (role host) or from this app's own create, whichever is first; null means no group and makes every wrapper inert.
/// A known group takes sends whatever the lane or the launch-feature read says, so a host never takes a group's message
/// in its own session. It is followed unless the server says it does not offer group chat: subscribed on every lane
/// connection (a reconnect keeps its epoch, so each Connected edge counts), re-read after each burst of nudges, and
/// dropped when a read says the viewer may not see it.
public sealed class GroupChatSession : ReactiveObject, IGroupChatFeedSource, IDisposable {
    public const int EntryPageSize = 200;
    public static readonly TimeSpan NudgeWait = TimeSpan.FromMilliseconds(250);

    readonly IGroupChatClient _client;
    readonly IServerLane _lane;
    readonly Action<string> _log;
    readonly Lock _lock = new();
    readonly BehaviorSubject<string?> _groupIds = new(null);
    readonly BehaviorSubject<GroupChatState?> _state = new(null);
    readonly BehaviorSubject<string?> _sendsTo = new(null);
    readonly SemaphoreSlim _reads = new(1, 1);
    readonly CancellationTokenSource _lifetime = new();
    readonly CompositeDisposable _subscriptions = new();
    readonly ITimer _nudge;
    readonly GroupChatHubHolds _holds;
    readonly HeldGroupChats? _heldGroups;
    /// The group being followed: set while the server offers group chat and a group is known.
    string? _followed;
    /// A group a read found closed: it gives way to any other group the row lists or a create adopts.
    string? _closed;
    /// The group this session holds a hub subscription for, and the subscribe call last made for it.
    string? _held;
    Task _subscribing = Task.CompletedTask;
    GroupChatDetailDto? _detail;
    List<GroupChatEntryDto> _entries = [];
    readonly HashSet<string> _cursors = new(StringComparer.Ordinal);
    string? _after;
    bool _disposed;

    /// <param name="held">Where the app gathers the details its views hold.</param>
    public GroupChatSession(IObservable<AgentRow> row, IGroupChatClient client, IServerLane lane, GroupChatAvailability availability,
            TimeProvider time, Action<string> log, HeldGroupChats? held = null) {
        _client = client;
        _heldGroups = held;
        _lane = lane;
        _log = log;
        _holds = GroupChatHubHolds.For(lane);
        Row = row;
        _nudge = time.CreateTimer(_ => OnNudgeElapsed(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        GroupIds = _groupIds.DistinctUntilChanged().Replay(1).RefCount();
        State = _state.DistinctUntilChanged().ObserveOn(RxSchedulers.MainThreadScheduler);
        SendsTo = _sendsTo.DistinctUntilChanged().ObserveOn(RxSchedulers.MainThreadScheduler);

        _subscriptions.Add(row
            .Select(r => r.GroupChat is { } membership && GroupChatKeeper.Keeps(membership) ? membership.GroupId : null)
            .Where(id => id is not null)
            .Subscribe(id => Adopt(id!), ex => _log($"group chat row: {ex.Message}")));
        _subscriptions.Add(availability.Available.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(available => IsAvailable = available, ex => _log($"group chat availability: {ex.Message}")));

        var connects = lane.Status
            .DistinctUntilChanged(s => (s.State, s.Epoch))
            .Where(s => s.State == ServerLaneState.Connected);
        var offered = _groupIds
            .CombineLatest(availability.Available.Select(a => (bool?)a).StartWith((bool?)null).DistinctUntilChanged(),
                (id, available) => available == false ? null : id)
            .DistinctUntilChanged()
            .Replay(1).RefCount();
        _subscriptions.Add(GroupIds.Subscribe(Route, ex => _log($"group chat route: {ex.Message}")));
        var follows = Observable.Switch(offered
            .Select(id => id is null ? Observable.Return<string?>(null) : connects.Select(_ => (string?)id)));
        _subscriptions.Add(Observable.Switch(follows.Select(id => Observable.FromAsync(ct => FollowAsync(id, ct))))
            .Subscribe(_ => { }, ex => _log($"group chat follow: {ex.Message}")));
        _subscriptions.Add(lane.GroupChatChanged.Subscribe(OnNudge, ex => _log($"group chat nudge: {ex.Message}")));
    }

    public IObservable<string?> GroupIds { get; }

    /// The workspace's own row; the group follows it while that row keeps it (see <see cref="GroupChatKeeper"/>).
    public IObservable<AgentRow> Row { get; }

    /// Replays the latest state on subscribe and delivers on the UI thread.
    public IObservable<GroupChatState?> State { get; }

    /// The server offers group chat.
    public bool IsAvailable {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// The group a send goes to, delivered on the UI thread: set once a group is known, before its first read lands;
    /// cleared only when a read or a write says the viewer may not see it.
    public IObservable<string?> SendsTo { get; }

    /// The open group the session follows; null without one or while the followed group is closed. Read off any thread.
    public string? GroupId {
        get {
            lock (_lock) return _groupIds.Value is { } id && id != _closed ? id : null;
        }
    }

    /// From the row's listing or this app's own create; an open group already known stays, a closed one gives way.
    public void Adopt(string groupId) {
        lock (_lock) {
            if (_disposed || groupId == _closed || (_groupIds.Value is { } known && known != _closed)) return;
            _groupIds.OnNext(groupId);
        }
    }

    /// Pages entries after the last cursor until next_cursor is null.
    public async Task RefreshEntriesAsync(CancellationToken ct) {
        string? groupId;
        lock (_lock) groupId = _followed;
        if (groupId is null) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        try {
            await _reads.WaitAsync(linked.Token).ConfigureAwait(false);
        } catch (OperationCanceledException) {
            return;
        }
        try {
            if (await ReadEntriesAsync(groupId, linked.Token).ConfigureAwait(false)) Publish(groupId);
        } catch (OperationCanceledException) when (linked.IsCancellationRequested) {
        } finally {
            _reads.Release();
        }
    }

    async Task FollowAsync(string? groupId, CancellationToken ct) {
        string? released;
        lock (_lock) {
            if (_disposed) return;
            released = _held is { } held && held != groupId ? held : null;
            if (released is not null) _held = null;
            if (_followed is not null && groupId is not null && _followed != groupId) Forget();
            _followed = groupId;
            if (groupId is not null && _held is null) {
                _held = groupId;
                _holds.Hold(groupId);
            }
        }
        if (released is not null) Release(released);
        if (groupId is null) {
            Clear(null);
            Route(_groupIds.Value);
            return;
        }
        Route(groupId);
        try {
            await _holds.Released(groupId).WaitAsync(ct).ConfigureAwait(false);
            Task<(HubCallOutcome Outcome, GroupChatDetailDto? Detail)> subscribing;
            // Started under the lock, so an unsubscribe released after it always waits for it.
            lock (_lock) {
                if (_disposed) return;
                subscribing = _lane.SubscribeToGroupChatAsync(groupId, ct);
                _subscribing = subscribing;
            }
            var (outcome, _) = await subscribing.ConfigureAwait(false);
            if (outcome.Result == HubCallResult.Denied) {
                _log($"group chat {groupId}: not readable");
                Clear(groupId);
                return;
            }
            if (outcome.Result != HubCallResult.Ok) _log($"group chat {groupId}: subscribe {outcome.Result}: {outcome.Reason}");
            await RefreshAsync(groupId, ct).ConfigureAwait(false);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        }
    }

    /// True when the detail was read and published.
    async Task<bool> RefreshAsync(string groupId, CancellationToken ct) {
        await _reads.WaitAsync(ct).ConfigureAwait(false);
        try {
            var read = await _client.GetAsync(groupId, ct).ConfigureAwait(false);
            var detailRead = false;
            switch (read.Kind) {
                case GroupChatCallKind.Ok when read.Value is { } detail:
                    lock (_lock) {
                        if (_followed != groupId) return false;
                        detailRead = true;
                        _detail = detail;
                        if (detail.State == GroupChatStates.Closed) _closed = groupId;
                    }
                    break;
                case GroupChatCallKind.NotFound or GroupChatCallKind.Forbidden:
                    Clear(groupId);
                    return false;
                default:
                    _log($"group chat {groupId}: detail read {read.Kind}");
                    break;
            }
            await ReadEntriesAsync(groupId, ct).ConfigureAwait(false);
            return Publish(groupId) && detailRead;
        } finally {
            _reads.Release();
        }
    }

    /// False when the group is no longer readable; called under the read gate.
    async Task<bool> ReadEntriesAsync(string groupId, CancellationToken ct) {
        while (true) {
            string? after;
            lock (_lock) {
                if (_followed != groupId) return false;
                after = _after;
            }
            var page = await _client.EntriesAsync(groupId, after, EntryPageSize, ct).ConfigureAwait(false);
            if (page is not { Kind: GroupChatCallKind.Ok, Value: { } value }) {
                if (page.Kind is GroupChatCallKind.NotFound or GroupChatCallKind.Forbidden) {
                    Clear(groupId);
                    return false;
                }
                _log($"group chat {groupId}: entries read {page.Kind}");
                return true;
            }
            lock (_lock) {
                if (_followed != groupId) return false;
                foreach (var entry in value.Entries)
                    if (_cursors.Add(entry.Cursor)) _entries.Add(entry);
                if (value.NextCursor is { } next) _after = next;
                else if (value.Entries.Length > 0) _after = value.Entries[^1].Cursor;
            }
            if (value.NextCursor is null || value.Entries.Length == 0) return true;
        }
    }

    bool Publish(string groupId) {
        GroupChatDetailDto published;
        lock (_lock) {
            if (_disposed || _followed != groupId || _detail is not { } detail) return false;
            _state.OnNext(new GroupChatState(detail, [.. _entries]));
            published = detail;
        }
        _heldGroups?.Hold(this, published);
        return true;
    }

    /// Forgets what was read, so a later read starts over; null clears whatever group was followed. A group the
    /// viewer may not read takes no sends either.
    void Clear(string? groupId) {
        lock (_lock) {
            if (_disposed || (groupId is not null && _followed != groupId)) return;
            Forget();
            _state.OnNext(null);
            _sendsTo.OnNext(null);
        }
        _heldGroups?.Hold(this, null);
    }

    void Forget() {
        _detail = null;
        _entries = [];
        _cursors.Clear();
        _after = null;
    }

    /// A write answered that the viewer may not see this group: it takes no sends and its state is forgotten.
    public void NotReadable(string groupId) => Clear(groupId);

    void Route(string? groupId) {
        lock (_lock) {
            if (!_disposed) _sendsTo.OnNext(groupId);
        }
    }

    void OnNudge(string groupId) {
        lock (_lock) {
            if (_disposed || _followed != groupId) return;
        }
        _nudge.Change(NudgeWait, Timeout.InfiniteTimeSpan);
    }

    void OnNudgeElapsed() {
        string? groupId;
        lock (_lock) groupId = _disposed ? null : _followed;
        if (groupId is null) return;
        _ = NudgedAsync(groupId);
    }

    /// Reads the followed group again now, for what changes without the server saying so. True once the detail was read and
    /// published, which publishes nothing new when it reads the same.
    public async Task<bool> RereadAsync() {
        string? groupId;
        lock (_lock) groupId = _disposed ? null : _followed;
        if (groupId is null) return false;
        try {
            return await RefreshAsync(groupId, _lifetime.Token).ConfigureAwait(false);
        } catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) {
            return false;
        } catch (Exception ex) {
            _log($"group chat {groupId}: reread failed: {ex.Message}");
            return false;
        }
    }

    async Task NudgedAsync(string groupId) {
        try {
            await RefreshAsync(groupId, _lifetime.Token).ConfigureAwait(false);
        } catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) {
        } catch (Exception ex) {
            _log($"group chat {groupId}: refresh failed: {ex.Message}");
        }
    }

    /// The last holder unsubscribes, after this session's own subscribe so the two never cross.
    void Release(string groupId) {
        if (!_holds.Release(groupId)) return;
        Task after;
        lock (_lock) after = _subscribing;
        _holds.Releasing(groupId, UnsubscribeAsync(groupId, after));
    }

    async Task UnsubscribeAsync(string groupId, Task after) {
        try {
            await after.ConfigureAwait(false);
        } catch (Exception) {
        }
        try {
            var outcome = await _lane.UnsubscribeFromGroupChatAsync(groupId, CancellationToken.None).ConfigureAwait(false);
            if (outcome.Result != HubCallResult.Ok) _log($"group chat {groupId}: unsubscribe {outcome.Result}");
        } catch (Exception ex) {
            _log($"group chat {groupId}: unsubscribe failed: {ex.Message}");
        }
    }

    public void Dispose() {
        string? held;
        lock (_lock) {
            if (_disposed) return;
            _disposed = true;
            held = _held;
            _held = null;
            _followed = null;
        }
        _lifetime.Cancel();
        _subscriptions.Dispose();
        _nudge.Dispose();
        _heldGroups?.Hold(this, null);
        if (held is not null) Release(held);
    }
}
