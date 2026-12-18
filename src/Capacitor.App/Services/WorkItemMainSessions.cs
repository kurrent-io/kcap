namespace Capacitor.App.Services;

/// Each work item's question chat on this machine only, kept in app state so it survives a restart.
/// A choice the store fails to write still holds for this run.
public sealed class WorkItemMainSessions {
    readonly IAppStateStore _state;
    readonly Lock _lock = new();
    readonly Dictionary<string, string> _byWorkItem = new(StringComparer.Ordinal);
    readonly HashSet<string> _changedThisRun = new(StringComparer.Ordinal);

    readonly Func<string, string, Task<bool>>? _removeFromWorkItem;
    readonly TimeProvider _time;
    // ponytail: spaced tries cover a server that hasn't recorded the session yet; one still failing after them stays matchable.
    static readonly TimeSpan[] RemoveRetries = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];

    /// <param name="removeFromWorkItem">Marks a session as not belonging to a work item; false when the server refused.</param>
    public WorkItemMainSessions(IAppStateStore state, Func<string, string, Task<bool>>? removeFromWorkItem = null, TimeProvider? time = null) {
        _state = state;
        _removeFromWorkItem = removeFromWorkItem;
        _time = time ?? TimeProvider.System;
        _ = LoadAsync();
    }

    /// The chat launched as <paramref name="agentId"/> has its session. The session replaces the agent id unless another
    /// chat has since, and is marked as not the work item's either way, so nothing attaches it there later.
    public async Task SessionKnownAsync(string workItemId, string agentId, string sessionId) {
        if (Get(workItemId) == agentId) Set(workItemId, sessionId);
        if (_removeFromWorkItem is null) return;
        for (var attempt = 0; !await _removeFromWorkItem(workItemId, sessionId) && attempt < RemoveRetries.Length; attempt++)
            await Task.Delay(RemoveRetries[attempt], _time);
    }

    public string? Get(string workItemId) {
        lock (_lock) return _byWorkItem.GetValueOrDefault(workItemId);
    }

    public void Set(string workItemId, string id) {
        lock (_lock) {
            if (_byWorkItem.GetValueOrDefault(workItemId) == id) return;
            _byWorkItem[workItemId] = id;
            _changedThisRun.Add(workItemId);
        }
        _ = _state.UpdateAsync(s => s with {
            MainSessionByWorkItem = new Dictionary<string, string>(s.MainSessionByWorkItem ?? new Dictionary<string, string>(), StringComparer.Ordinal) {
                [workItemId] = id,
            },
        });
    }

    // Recorded even when nothing is held yet: a load still out would otherwise bring the stored chat back.
    public void Remove(string workItemId) {
        lock (_lock) {
            _byWorkItem.Remove(workItemId);
            _changedThisRun.Add(workItemId);
        }
        _ = _state.UpdateAsync(s => s with {
            MainSessionByWorkItem = (s.MainSessionByWorkItem ?? new Dictionary<string, string>())
                .Where(pair => pair.Key != workItemId).ToDictionary(StringComparer.Ordinal),
        });
    }

    // A choice made before the load lands is newer than the stored one.
    async Task LoadAsync() {
        var stored = (await _state.LoadAsync().ConfigureAwait(false)).MainSessionByWorkItem;
        if (stored is null) return;
        lock (_lock)
            foreach (var (workItemId, id) in stored)
                if (!_changedThisRun.Contains(workItemId)) _byWorkItem[workItemId] = id;
    }
}
