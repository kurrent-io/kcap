using Capacitor.Cli.Core.Harness;

namespace Capacitor.Cli.Commands;

/// <summary>One routed server session: a parent plus the correlated children its own call imports
/// inline. Children never become top-level sessions, so a unit counts as one everywhere.</summary>
internal sealed record RoutedUnit(
    ImportCommand.SessionClassification                Parent,
    IReadOnlyList<ImportCommand.SessionClassification> Children) {
    public bool Eligible => Parent.Status is ImportCommand.ClassificationStatus.New or ImportCommand.ClassificationStatus.Partial;

    public IEnumerable<ImportCommand.SessionClassification> Members => Children.Prepend(Parent);
}

internal static class RoutedUnits {
    public static List<RoutedUnit> Build(IReadOnlyList<ImportCommand.SessionClassification> routed) {
        var ids      = PlanKeys(routed);
        var children = routed
            .Where(c => IsCorrelatedChild(c, ids))
            .ToLookup(c => (c.Vendor, ParentOf(c)!));

        return routed
            .Where(c => !IsCorrelatedChild(c, ids))
            .Select(parent => new RoutedUnit(parent, [.. children[(parent.Vendor, parent.SessionId)]]))
            .ToList();
    }

    /// <summary>A parent is named by vendor and session id: two vendors can hold sessions under the same id.</summary>
    public static HashSet<(HarnessId Vendor, string SessionId)> PlanKeys(IEnumerable<ImportCommand.SessionClassification> routed) =>
        routed.Select(c => (c.Vendor, c.SessionId)).ToHashSet();

    public static bool IsCorrelatedChild(ImportCommand.SessionClassification c, ISet<(HarnessId Vendor, string SessionId)> planKeys) =>
        ParentOf(c) is { } p && planKeys.Contains((c.Vendor, p));

    static string? ParentOf(ImportCommand.SessionClassification c) =>
        c.SourceMeta is { } meta
     && meta.TryGetValue("IsSubagentChild", out var isChild) && isChild is true
     && meta.TryGetValue("ParentSessionId", out var parent) ? parent as string : null;
}
