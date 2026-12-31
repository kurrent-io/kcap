namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

public sealed class WorkItemPageBlockerGraph {
    readonly IReadOnlyDictionary<string, HashSet<string>> _blockersByPartId;

    public WorkItemPageBlockerGraph(IReadOnlyDictionary<string, HashSet<string>> blockersByPartId) {
        _blockersByPartId = blockersByPartId;
    }

    public static WorkItemPageBlockerGraph Empty { get; } = new(new Dictionary<string, HashSet<string>>());

    public bool IsBlockedBy(string partId, string blockerId) =>
        _blockersByPartId.TryGetValue(partId, out var blockers) && blockers.Contains(blockerId);

    public bool DependsOn(string partId, string otherId) {
        var visited = new HashSet<string>(StringComparer.Ordinal) { partId };
        var toVisit = new Stack<string>([partId]);
        while (toVisit.TryPop(out var current)) {
            if (current == otherId) return true;
            if (!_blockersByPartId.TryGetValue(current, out var blockers)) continue;

            foreach (var blocker in blockers)
                if (visited.Add(blocker)) toVisit.Push(blocker);
        }
        return false;
    }
}
