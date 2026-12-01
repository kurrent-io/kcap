using System.Runtime.CompilerServices;

namespace Capacitor.App.ViewModels.GroupChats;

/// The hub keeps one group subscription per connection however many workspaces follow the group, and runs a
/// connection's calls in parallel. So only the last workspace to let a group go unsubscribes, and a subscribe waits
/// for an unsubscribe still out, which could otherwise land after it and silence the group.
internal sealed class GroupChatHubHolds {
    static readonly ConditionalWeakTable<IServerLane, GroupChatHubHolds> ByLane = new();

    readonly Lock _lock = new();
    readonly Dictionary<string, int> _holders = new(StringComparer.Ordinal);
    readonly Dictionary<string, Task> _releasing = new(StringComparer.Ordinal);

    public static GroupChatHubHolds For(IServerLane lane) => ByLane.GetValue(lane, static _ => new());

    public void Hold(string groupId) {
        lock (_lock) _holders[groupId] = _holders.GetValueOrDefault(groupId) + 1;
    }

    /// True when the caller was the last holder and should unsubscribe, reporting the call through <see cref="Releasing"/>.
    public bool Release(string groupId) {
        lock (_lock) {
            if (!_holders.TryGetValue(groupId, out var count)) return false;
            if (count > 1) {
                _holders[groupId] = count - 1;
                return false;
            }
            _holders.Remove(groupId);
            return true;
        }
    }

    /// The unsubscribe must not fault: a subscribe awaits it.
    public void Releasing(string groupId, Task unsubscribe) {
        lock (_lock) _releasing[groupId] = unsubscribe;
        unsubscribe.ContinueWith(_ => {
            lock (_lock)
                if (_releasing.TryGetValue(groupId, out var current) && current == unsubscribe) _releasing.Remove(groupId);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// Completes once no unsubscribe of the group is out.
    public Task Released(string groupId) {
        lock (_lock) return _releasing.GetValueOrDefault(groupId) ?? Task.CompletedTask;
    }
}
