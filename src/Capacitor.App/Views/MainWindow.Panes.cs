using Avalonia.Controls;
using Avalonia.Layout;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Views;

/// Session panes, split like editor groups. The view model owns the workspaces: the current one shows in
/// the active pane and the others stay open beside it, one to a pane. A session dragged from the rail
/// opens beside the pane whose edge it lands on, or in the pane whose middle it lands on.
public partial class MainWindow {
    // Most recently active first.
    readonly List<SessionPane> _panes = [];

    SessionPane ActivePane => _panes[0];

    void BindPanes() {
        PaneArea.Child = NewPane();
        SessionDrag.Attach(SessionRail, PaneShowing, Drop);
    }

    SessionPane NewPane() {
        var pane = new SessionPane();
        pane.Activated += Activate;
        pane.CloseRequested += ClosePane;
        _panes.Add(pane);
        return pane;
    }

    /// The pane showing the current workspace becomes the active one, or else the active pane shows it.
    /// A pane whose workspace closed goes, as does an empty one left behind, and a workspace beside the
    /// current one that no pane shows any longer is released.
    void SyncPanes() {
        if (ViewModel is not { } vm || _panes.Count == 0) return;
        var current = vm.CurrentWorkspace;
        if (current is not null && _panes.Find(pane => ReferenceEquals(pane.Workspace, current)) is { } showing) Front(showing);
        else ActivePane.Workspace = current;
        foreach (var pane in _panes.Skip(1).ToArray())
            if (pane.Workspace is not { } held || !vm.Besides.Contains(held)) Discard(pane);
        foreach (var orphan in vm.Besides.Where(held => !_panes.Exists(pane => ReferenceEquals(pane.Workspace, held))).ToArray())
            vm.ReleaseWorkspace(orphan);
        foreach (var pane in _panes) {
            pane.IsSplit = _panes.Count > 1;
            pane.Classes.Set("active", pane == ActivePane);
        }
    }

    void Activate(SessionPane pane) {
        if (pane != ActivePane && pane.Workspace is { } workspace) ViewModel?.ActivateWorkspace(workspace);
    }

    void ClosePane(SessionPane pane) {
        if (_panes.Count < 2) return;
        if (pane == ActivePane && _panes[1].Workspace is { } next) ViewModel?.ActivateWorkspace(next);
        Discard(pane);
        SyncPanes();
    }

    SessionPane? PaneShowing(RailSessionViewModel row) =>
        ViewModel?.OpenWorkspaceFor(row.Id, row.Origin()) is { } open ? _panes.Find(pane => ReferenceEquals(pane.Workspace, open)) : null;

    void Drop(SessionPane target, RailSessionViewModel row, Dock? side) {
        if (ViewModel is not { } vm) return;
        if (PaneShowing(row) is { } showing) {
            if (showing == target) Activate(target);
            else Move(showing, target, side);
            return;
        }
        if (side is not { } edge) {
            Activate(target);
            vm.OpenSession(row.Id, row.Origin());
            return;
        }
        var pane = NewPane();
        AddBeside(target, edge, pane);
        Front(pane);
        if (!vm.OpenSessionBeside(row.Id, row.Origin())) Discard(pane);
        SyncPanes();
    }

    // A workspace sits in one pane only, so an open session's pane moves to where it was dropped.
    void Move(SessionPane pane, SessionPane target, Dock? side) {
        Detach(pane);
        if (side is { } edge) AddBeside(target, edge, pane);
        else {
            Replace(target, pane);
            _panes.Remove(target);
            target.Workspace = null;
        }
        Front(pane);
        if (pane.Workspace is { } workspace) ViewModel?.ActivateWorkspace(workspace);
        SyncPanes();
    }

    void Front(SessionPane pane) {
        _panes.Remove(pane);
        _panes.Insert(0, pane);
    }

    void Discard(SessionPane pane) {
        _panes.Remove(pane);
        Detach(pane);
        pane.Workspace = null;
    }

    void AddBeside(SessionPane target, Dock side, SessionPane pane) {
        var orientation = side is Dock.Left or Dock.Right ? Orientation.Horizontal : Orientation.Vertical;
        if (target.Parent is not PaneSplit split || split.Orientation != orientation) {
            split = new PaneSplit(orientation);
            Replace(target, split);
            split.Lay([(target, 1)]);
        }
        var parts = split.Parts.ToList();
        var index = parts.FindIndex(p => p.Part == target);
        var half = parts[index].Weight / 2;
        parts[index] = (target, half);
        parts.Insert(side is Dock.Left or Dock.Top ? index : index + 1, (pane, half));
        split.Lay(parts);
    }

    // The part next to it takes its room; a split left holding one part gives way to that part.
    void Detach(Control part) {
        if (part.Parent is not PaneSplit split) return;
        var parts = split.Parts.ToList();
        var index = parts.FindIndex(p => p.Part == part);
        var heir = index > 0 ? index - 1 : 1;
        parts[heir] = (parts[heir].Part, parts[heir].Weight + parts[index].Weight);
        parts.RemoveAt(index);
        split.Lay(parts);
        if (parts is not [var (only, _)]) return;
        split.Lay([]);
        Replace(split, only);
    }

    void Replace(Control old, Control replacement) {
        if (old.Parent is not PaneSplit parent) PaneArea.Child = replacement;
        else if (replacement is PaneSplit inner && inner.Orientation == parent.Orientation) parent.Lay(Inline(parent, old, inner));
        else parent.Swap(old, replacement);
    }

    // A split inside one of the same orientation hands its parts to the outer one, each keeping its share.
    static (Control, double)[] Inline(PaneSplit outer, Control old, PaneSplit inner) {
        var parts = inner.Parts;
        var total = parts.Sum(p => p.Weight);
        inner.Lay([]);
        return [.. outer.Parts.SelectMany(p => p.Part != old ? [p] : parts.Select(q => (q.Part, p.Weight * q.Weight / total)))];
    }
}
