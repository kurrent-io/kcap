namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

internal sealed class WorkItemPartRowState {
    readonly HashSet<string> _expanded = new(StringComparer.Ordinal);
    readonly HashSet<string> _toExpand = new(StringComparer.Ordinal);
    readonly HashSet<string> _arrivals = new(StringComparer.Ordinal);
    readonly HashSet<string> _reveals = new(StringComparer.Ordinal);

    public bool IsExpanded(string partId) => _expanded.Contains(partId);

    public void SetExpanded(string partId, bool expanded) {
        _toExpand.Remove(partId);
        if (expanded) _expanded.Add(partId);
        else _expanded.Remove(partId);
    }

    public void ExpandWhenShown(string partId) {
        if (!_expanded.Contains(partId)) _toExpand.Add(partId);
    }

    public bool ExpandsWhenShown(string partId) => _toExpand.Contains(partId);

    public void MarkArrived(string partId) => _arrivals.Add(partId);

    public bool TakeArrival(string partId) => _arrivals.Remove(partId);

    public void RevealWhenShown(string partId) => _reveals.Add(partId);

    public bool TakeReveal(string partId) => _reveals.Remove(partId);
}
