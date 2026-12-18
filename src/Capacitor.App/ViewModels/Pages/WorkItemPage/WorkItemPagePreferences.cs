namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

internal sealed class WorkItemPagePreferences(ISet<string> flipped) {
    const string BoardKey = "board";
    // Spelled for the graph this layout replaced, so a viewer who picked it still gets it.
    const string TreeKey = "graph";

    public WorkItemPageLayout Layout {
        get => flipped.Contains(TreeKey) ? WorkItemPageLayout.Tree
            : flipped.Contains(BoardKey) ? WorkItemPageLayout.Board
            : WorkItemPageLayout.List;
        set {
            flipped.Remove(BoardKey);
            flipped.Remove(TreeKey);
            if (value == WorkItemPageLayout.Board) flipped.Add(BoardKey);
            else if (value == WorkItemPageLayout.Tree) flipped.Add(TreeKey);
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
