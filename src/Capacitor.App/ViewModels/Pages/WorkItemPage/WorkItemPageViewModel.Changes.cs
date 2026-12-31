using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Linq;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

public sealed partial class WorkItemPageViewModel {
    const int MaxSliceTitle = 200;

    async Task<bool> ChangeAsync(Func<CancellationToken, Task<bool>> change, string failure) {
        Message = null;
        var recorded = await change(CancellationToken.None);
        if (IsDisposed) return recorded;
        // A multi-step change can fail after an earlier step landed, so a failure rereads too.
        if (!recorded) Message = failure;
        _rereads.OnNext(Unit.Default);
        return recorded;
    }

    async Task<SessionRenameResult> SaveAsync(Func<Task<bool>> send, Action showSaved, string saved) {
        Message = null;
        var recorded = await send();
        var result = recorded ? new SessionRenameResult(true, saved, null) : new SessionRenameResult(false, null, null);
        if (IsDisposed) return result;
        if (recorded) showSaved();
        _rereads.OnNext(Unit.Default);
        return result;
    }

    Task MakePartAsync(WorkItemPageLooseEnd looseEnd) =>
        ChangeAsync(ct => _api.MakePartAsync(WorkItemId, looseEnd.LooseEndId, ct), "Couldn't make a slice from that loose end");

    Task RemovePartAsync(WorkItemPagePart part) =>
        ChangeAsync(ct => _api.RemovePartAsync(WorkItemId, part.Id, ct), "Couldn't delete that slice");

    Task RemoveSessionAsync(WorkItemPageSession session) =>
        ChangeAsync(ct => _api.RemoveSessionAsync(WorkItemId, session.SessionId, ct), "Couldn't remove that session");

    internal async Task SetStatusAsync(string partId, string status) {
        var handsBack = status.Length == 0;
        if (!handsBack) {
            _pending.SetStatus(partId, status);
            Rebuild();
        }
        var recorded = await ChangeAsync(ct => _api.SetStatusAsync(partId, handsBack ? null : status, ct), "Couldn't set that status");
        // Recorded, a set status stays until a read shows it; refused, a hand-back changed nothing.
        if (recorded != handsBack) return;
        _pending.ForgetStatus(partId, handsBack ? null : status);
        Rebuild();
    }

    internal async Task<bool> SetBlockerAsync(string partId, string blockerId, bool isBlocker) {
        _pending.SetBlocker(partId, blockerId, isBlocker);
        Rebuild();
        if (await ChangeAsync(ct => _api.SetWaitAsync(partId, blockerId, isBlocker, ct),
                isBlocker ? "Couldn't make that slice wait" : "Couldn't stop that slice waiting")) return true;
        if (IsDisposed) return false;
        _pending.ForgetBlocker(partId, blockerId, isBlocker);
        Rebuild();
        return false;
    }

    Task MoveSessionsAsync(IReadOnlyList<string> sessionIds, string containerId) {
        if (containerId != WorkItemId) PartRows.ExpandWhenShown(containerId);
        return SendWithSessionsMovedAsync(sessionIds, containerId, async ct => {
            foreach (var id in sessionIds)
                if (!await _api.MoveSessionAsync(containerId, id, ct)) return false;
            return true;
        }, sessionIds.Count == 1 ? "Couldn't move that session" : "Couldn't move those sessions");
    }

    async Task MakeSliceFromSessionAsync(WorkItemPageSession session, WorkStatus status) {
        var title = ClipSliceTitle(session.Title);
        string? sliceId = null;
        var moved = false;
        var made = await SendWithSessionsMovedAsync([session.SessionId], to: null, async ct =>
                (sliceId = await _api.AddPartAsync(WorkItemId, title, ct)) is not null
                && (moved = await _api.MoveSessionAsync(sliceId, session.SessionId, ct))
                && await _api.SetStatusAsync(sliceId, status.Wire(), ct),
            "Couldn't make a slice from that session");
        if (!made) {
            if (sliceId is not null && !IsDisposed)
                Message = moved ? "Moved the session into a new slice, but couldn't set its status" : "Made the slice, but couldn't move the session into it";
            return;
        }
        _pending.SetStatus(sliceId!, status.Wire());
        Rebuild();
    }

    async Task<bool> SendWithSessionsMovedAsync(IReadOnlyList<string> sessionIds, string? to, Func<CancellationToken, Task<bool>> change, string failure) {
        _pending.MoveSessions(sessionIds, to, _containerIdBySessionId);
        Rebuild();
        if (await ChangeAsync(change, failure)) return true;
        if (IsDisposed) return false;
        _pending.ForgetSessionMoves(sessionIds, to);
        Rebuild();
        return false;
    }

    async Task MoveSliceAsync(WorkItemPagePart part, List<string> order, WorkStatus? status) {
        var reorders = !order.SequenceEqual(_partOrder);
        if (reorders) _pending.SetOrder(order);
        if (status is { } newStatus) await part.SetStatusCommand.Execute(newStatus.Wire());
        else Rebuild();
        if (!reorders) return;

        var recorded = await _api.OrderPartsAsync(WorkItemId, order, CancellationToken.None);
        if (IsDisposed || !_pending.IsPendingOrder(order)) return;
        if (!recorded) {
            _pending.ForgetOrder();
            Message = "Couldn't move that slice";
            Rebuild();
        }
        _rereads.OnNext(Unit.Default);
    }

    static string ClipSliceTitle(string title) => title.Length > MaxSliceTitle ? title[..MaxSliceTitle] : title;

    public string NewPartTitle { get; set => this.RaiseAndSetIfChanged(ref field, value); } = "";

    public WorkStatus? Composing { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public ReadOnlyCollection<WorkItemPageStatusOption> Statuses { get; } = new([
        new(WorkStatus.Open), new(WorkStatus.InProgress), new(WorkStatus.InReview), new(WorkStatus.Blocked), new(WorkStatus.Done),
    ]);

    public ReactiveCommand<WorkStatus, Unit> ComposeCommand { get; }
    public ReactiveCommand<Unit, Unit> AddPartCommand { get; }
    public ReactiveCommand<WorkItemPageLooseEnd, Unit> MakePartCommand { get; }

    public void CloseComposer() {
        if (Composing is null) return;
        Composing = null;
        NewPartTitle = "";
        Rebuild();
    }

    void Compose(WorkStatus status) {
        if (!IsList) Show(WorkItemPageLayout.List);
        if (Composing == status && Groups.Any(group => group is WorkItemPageStatusGroup { IsComposing: true, IsExpanded: true })) return;
        Preferences.ExpandStatusGroup(status);
        Composing = status;
        Rebuild();
    }

    IObservable<bool> CanAddPart() =>
        this.WhenAnyValue(x => x.NewPartTitle, x => x.Composing, (title, status) => status is not null && !string.IsNullOrWhiteSpace(title));

    void AddPart() => _ = AddPartAsync(Composing!.Value);

    async Task AddPartAsync(WorkStatus status) {
        var title = ClipSliceTitle(NewPartTitle.Trim());
        NewPartTitle = "";
        string? sliceId = null;
        var added = await ChangeAsync(async ct => (sliceId = await _api.AddPartAsync(WorkItemId, title, ct)) is not null
                && (status == WorkStatus.Open || await _api.SetStatusAsync(sliceId, status.Wire(), ct)),
            "Couldn't add that slice");
        if (!added) {
            if (IsDisposed) return;
            if (sliceId is not null) Message = "Added the slice, but couldn't set its status";
            else if (NewPartTitle.Length == 0) NewPartTitle = title;
            return;
        }
        if (status != WorkStatus.Open) _pending.SetStatus(sliceId!, status.Wire());
        PartRows.MarkArrived(sliceId!);
        Rebuild();
    }
}
