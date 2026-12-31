namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

internal sealed class WorkItemPagePreferences(ISet<string> flipped) {
    // Spelled for the graph this layout replaced, so a viewer who picked it still gets it.
    const string TreeKey = "graph";

    public WorkItemPageLayout Layout {
        get => flipped.Contains(TreeKey) ? WorkItemPageLayout.Tree : WorkItemPageLayout.List;
        set {
            if (value == WorkItemPageLayout.Tree) flipped.Add(TreeKey);
            else flipped.Remove(TreeKey);
        }
    }

    public static bool IsExpandedByDefault(WorkStatus status) => status != WorkStatus.Done;

    public bool IsGroupExpanded(string groupKey, bool expandedByDefault) => expandedByDefault ^ flipped.Contains(groupKey);

    public void SetGroupExpanded(string groupKey, bool expanded, bool expandedByDefault) {
        if (expanded == expandedByDefault) flipped.Remove(groupKey);
        else flipped.Add(groupKey);
    }

    public void ExpandStatusGroup(WorkStatus status) => SetGroupExpanded(status.Wire(), true, IsExpandedByDefault(status));
}
