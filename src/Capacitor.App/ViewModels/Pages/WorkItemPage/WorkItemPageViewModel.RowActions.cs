using System.Reactive;
using Lucide.Avalonia;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

public sealed partial class WorkItemPageViewModel {
    public IReadOnlyList<RowMenuItem> CreateMenu(WorkItemPageSession session) => [
        new(LucideIconKind.X, "Remove from work item", () => _ = RemoveSessionAsync(session)),
    ];

    public IReadOnlyList<RowMenuItem> CreateMenu(WorkItemPagePart part, Action<WorkItemPagePart> showBlockerPicker) =>
        RowMenuItem.Grouped(
            CreateStartItems(part),
            CreateArrangeItems(part, showBlockerPicker),
            CreateStatusItems(part),
            CreateDeleteItems(part));

    List<RowMenuItem> CreateStartItems(WorkItemPagePart part) =>
        CanStartSession ? [new(LucideIconKind.Play, "Start session", () => _ = PickAsync(part.Id, part.Title))] : [];

    List<RowMenuItem> CreateArrangeItems(WorkItemPagePart part, Action<WorkItemPagePart> showBlockerPicker) {
        List<RowMenuItem> items = [];
        if (part.CanBeBlocked) items.Add(new(LucideIconKind.Hourglass, "Blocked by…", () => showBlockerPicker(part)));
        if (CreateMoveAction(part, step: -1) is { } moveUp) items.Add(new(LucideIconKind.ArrowUp, "Move up", moveUp));
        if (CreateMoveAction(part, step: 1) is { } moveDown) items.Add(new(LucideIconKind.ArrowDown, "Move down", moveDown));
        return items;
    }

    static List<RowMenuItem> CreateStatusItems(WorkItemPagePart part) =>
        [.. Enum.GetValues<WorkStatus>()
            .Where(status => status != part.Status)
            .Select(status => new RowMenuItem(
                status.Icon(),
                $"Move to {status.Label()}",
                () => part.SetStatusCommand.Execute(status.Wire()).Subscribe(),
                IconBrushKey: status.BrushKey()))];

    List<RowMenuItem> CreateDeleteItems(WorkItemPagePart part) =>
        [new(LucideIconKind.Trash, "Delete slice", () => _ = RemovePartAsync(part))];

    Action? CreateMoveAction(WorkItemPagePart part, int step) =>
        FindNeighbour(part, step) is { } neighbour ? CreatePlaceAction(part, neighbour, placeAfter: step > 0) : null;

    WorkItemPagePart? FindNeighbour(WorkItemPagePart part, int step) {
        var group = Groups.OfType<WorkItemPageStatusGroup>().FirstOrDefault(candidate => candidate.Parts.Contains(part));
        if (group is null) return null;
        var siblings = group.Parts.ToList();
        var index = siblings.IndexOf(part) + step;
        return index >= 0 && index < siblings.Count ? siblings[index] : null;
    }

    Action? CreatePlaceAction(WorkItemPagePart part, WorkItemPagePart target, bool placeAfter) {
        if (part.Id == target.Id) return null;

        var newOrder = _partOrder.Where(id => id != part.Id).ToList();
        newOrder.Insert(newOrder.IndexOf(target.Id) + (placeAfter ? 1 : 0), part.Id);
        WorkStatus? newStatus = target.Status == part.Status ? null : target.Status;
        if (newStatus is null && newOrder.SequenceEqual(_partOrder)) return null;

        return () => _ = MoveSliceAsync(part, newOrder, newStatus);
    }

    public static readonly Action Stay = () => { };

    Action? _pendingDrop;

    public string? DropPrompt { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public ReactiveCommand<Unit, Unit> ConfirmDropCommand { get; }
    public ReactiveCommand<Unit, Unit> CancelDropCommand { get; }

    public Action? DropOn(object dragged, object target) {
        if (IsBoard && dragged is not WorkItemPagePart) return null;

        return dragged switch {
            IReadOnlyList<string> sessionIds => DropSessionIds(sessionIds, target),
            WorkItemPageSession session => DropSession(session, target),
            WorkItemPagePart slice => DropSlice(slice, target),
            _ => null,
        };
    }

    Action? DropSessionIds(IReadOnlyList<string> sessionIds, object target) {
        if (sessionIds is [var sessionId]) return DropSession(CreateExternalSession(sessionId), target);

        return target switch {
            WorkItemPagePart slice => MoveSessions(sessionIds, slice.Id),
            WorkItemPageOtherSessionsGroup => MoveSessions(sessionIds, WorkItemId),
            _ => null,
        };
    }

    Action MoveSessions(IReadOnlyList<string> sessionIds, string containerId) {
        List<string> moving = [.. sessionIds.Where(id => _containerIdBySessionId.GetValueOrDefault(id) != containerId)];
        return moving.Count == 0 ? Stay : () => _ = MoveSessionsAsync(moving, containerId);
    }

    Action? DropSession(WorkItemPageSession session, object target) => target switch {
        WorkItemPagePart slice when Shows(slice.Sessions, session) => Stay,
        WorkItemPagePart slice => () => _ = MoveSessionsAsync([session.SessionId], slice.Id),

        WorkItemPageOtherSessionsGroup group when Shows(group.Sessions, session) => Stay,
        WorkItemPageOtherSessionsGroup group => Ask(
            $"Move “{session.Title}” to {group.Label}?",
            () => _ = MoveSessionsAsync([session.SessionId], WorkItemId)),

        WorkItemPageStatusGroup { Status: var status } => Ask(
            $"Make “{session.Title}” a new slice in {status.Label()}?",
            () => _ = MakeSliceFromSessionAsync(session, status)),

        _ => null,
    };

    static bool Shows(IEnumerable<WorkItemPageSession> shown, WorkItemPageSession session) =>
        shown.Any(s => s.SessionId == session.SessionId);

    Action? DropSlice(WorkItemPagePart slice, object target) => target switch {
        WorkItemPagePart onto when IsTree && onto.Id != slice.Id => DropSliceOnSlice(slice, onto),

        WorkItemPageOtherSessionsGroup group when slice.Sessions.Count > 0 => Ask(
            $"Move the sessions of “{slice.Title}” to {group.Label}?",
            () => _ = MoveSessionsAsync([.. slice.Sessions.Select(s => s.SessionId)], WorkItemId)),

        WorkItemPageStatusGroup { Status: var status } when status == slice.Status => Stay,
        WorkItemPageStatusGroup { Status: var status } => Ask(
            $"Move “{slice.Title}” to {status.Label()}?",
            () => slice.SetStatusCommand.Execute(status.Wire()).Subscribe()),

        _ => null,
    };

    Action? DropSliceOnSlice(WorkItemPagePart slice, WorkItemPagePart onto) {
        if (slice.BlockerIds.Contains(onto.Id)) return Stay;
        if (BlockerGraph.DependsOn(onto.Id, slice.Id)) return null;

        return Ask($"Mark “{slice.Title}” as blocked by “{onto.Title}”?", () => _ = SetBlockerAsync(slice.Id, onto.Id, true));
    }

    Action Ask(string prompt, Action drop) => () => {
        _pendingDrop = drop;
        DropPrompt = prompt;
    };

    void ConfirmDrop() {
        var drop = _pendingDrop;
        EndDropPrompt();
        drop?.Invoke();
    }

    void EndDropPrompt() {
        _pendingDrop = null;
        DropPrompt = null;
    }
}
