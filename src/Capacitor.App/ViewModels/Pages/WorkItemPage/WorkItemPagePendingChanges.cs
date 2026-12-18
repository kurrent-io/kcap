using Capacitor.Remote.Models;

namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

internal sealed class WorkItemPagePendingChanges {
    readonly Dictionary<string, string> _statusesByPartId = new(StringComparer.Ordinal);
    readonly Dictionary<(string PartId, string BlockerId), bool> _blockerChanges = [];
    readonly Dictionary<string, SessionMove> _sessionMovesBySessionId = new(StringComparer.Ordinal);
    List<string>? _partOrder;

    public void SetStatus(string partId, string status) => _statusesByPartId[partId] = status;

    /// Null forgets any overlay. A failed change passes its own value, so a newer change's overlay stays and no earlier
    /// unrecorded one comes back.
    public void ForgetStatus(string partId, string? status) {
        if (status is null || _statusesByPartId.GetValueOrDefault(partId) == status) _statusesByPartId.Remove(partId);
    }

    public string ResolveStatus(string partId, string readStatus) {
        if (_statusesByPartId.TryGetValue(partId, out var pending) && pending == readStatus) _statusesByPartId.Remove(partId);
        return _statusesByPartId.GetValueOrDefault(partId, readStatus);
    }

    public void SetOrder(List<string> order) => _partOrder = order;

    public void ForgetOrder() => _partOrder = null;

    public bool IsPendingOrder(List<string> order) => ReferenceEquals(_partOrder, order);

    public IReadOnlyList<WorkItemPartDetailDto> Order(IReadOnlyList<WorkItemPartDetailDto> parts) {
        var readOrder = parts.Select(part => part.WorkItemId).ToList();
        if (_partOrder is { } pending && IsSettled(pending, readOrder)) _partOrder = null;

        return _partOrder is { } order ? [.. parts.OrderBy(part => order.IndexOf(part.WorkItemId))] : parts;
    }

    public void SetBlocker(string partId, string blockerId, bool isBlocker) => _blockerChanges[(partId, blockerId)] = isBlocker;

    public void ForgetBlocker(string partId, string blockerId, bool isBlocker) {
        if (_blockerChanges.GetValueOrDefault((partId, blockerId), !isBlocker) == isBlocker) _blockerChanges.Remove((partId, blockerId));
    }

    public WorkItemPageBlockerGraph ResolveBlockers(IReadOnlyList<WorkItemPartDetailDto> parts) {
        var partIds = parts.Select(part => part.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var blockersByPartId = parts.ToDictionary(
            part => part.WorkItemId,
            part => part.WaitsOn.Select(blocker => blocker.WorkItemId).Where(partIds.Contains).ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);

        foreach (var (key, isBlocker) in _blockerChanges.ToList()) {
            var (partId, blockerId) = key;
            if (!blockersByPartId.TryGetValue(partId, out var blockers) || !partIds.Contains(blockerId) || blockers.Contains(blockerId) == isBlocker) {
                _blockerChanges.Remove(key);
                continue;
            }

            if (isBlocker) blockers.Add(blockerId);
            else blockers.Remove(blockerId);
        }
        return new(blockersByPartId);
    }

    public void MoveSessions(IEnumerable<string> sessionIds, string? to, IReadOnlyDictionary<string, string> containerIdBySessionId) {
        foreach (var sessionId in sessionIds) {
            var from = _sessionMovesBySessionId.TryGetValue(sessionId, out var earlier) ? earlier.From : containerIdBySessionId.GetValueOrDefault(sessionId);
            _sessionMovesBySessionId[sessionId] = new(from, to);
        }
    }

    public void ForgetSessionMoves(IEnumerable<string> sessionIds, string? to) {
        foreach (var sessionId in sessionIds)
            if (_sessionMovesBySessionId.TryGetValue(sessionId, out var move) && move.To == to) _sessionMovesBySessionId.Remove(sessionId);
    }

    public void ResolveSessionMoves(IReadOnlyList<WorkItemSessionDto> sessions, string workItemId) {
        var readContainerIdBySessionId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var session in sessions) readContainerIdBySessionId[session.SessionId] = GetContainerId(session, workItemId);

        foreach (var (sessionId, move) in _sessionMovesBySessionId.ToList())
            if (readContainerIdBySessionId.GetValueOrDefault(sessionId) != move.From) _sessionMovesBySessionId.Remove(sessionId);
    }

    public IEnumerable<string> ListSessionsIn(string containerId, IReadOnlyList<WorkItemSessionDto> sessions, string workItemId) {
        var stayed = sessions
            .Where(session => GetContainerId(session, workItemId) == containerId && !_sessionMovesBySessionId.ContainsKey(session.SessionId))
            .Select(session => session.SessionId);
        var movedIn = _sessionMovesBySessionId
            .Where(move => move.Value.To == containerId)
            .Select(move => move.Key);

        return stayed.Concat(movedIn)
            .OrderByDescending(sessionId => sessions.FirstOrDefault(session => session.SessionId == sessionId)?.LastActivityAt)
            .ThenBy(sessionId => sessionId, StringComparer.Ordinal);
    }

    static bool IsSettled(List<string> pendingOrder, List<string> readOrder) =>
        pendingOrder.SequenceEqual(readOrder) || !pendingOrder.ToHashSet(StringComparer.Ordinal).SetEquals(readOrder);

    static string GetContainerId(WorkItemSessionDto session, string workItemId) => session.PartId ?? workItemId;

    readonly record struct SessionMove(string? From, string? To);
}
