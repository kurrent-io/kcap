using System.Reactive;
using System.Reactive.Linq;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

public sealed class WorkItemPageBlockerOption : ReactiveObject {
    readonly string _partId;
    readonly WorkItemPageViewModel _page;

    internal WorkItemPageBlockerOption(string partId, WorkItemPartDetailDto candidate, WorkItemPageViewModel page) {
        _partId = partId;
        _page = page;

        Id = candidate.WorkItemId;
        Title = candidate.Title;
        IsSelected = page.BlockerGraph.IsBlockedBy(partId, Id);
        WouldCreateCycle = page.BlockerGraph.DependsOn(Id, partId);
        ToggleCommand = ReactiveCommand.CreateFromTask(ToggleAsync, Observable.Return(!WouldCreateCycle));
    }

    public string Id { get; }

    public string Title { get; }

    public bool IsSelected { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public bool WouldCreateCycle { get; }

    public ReactiveCommand<Unit, Unit> ToggleCommand { get; }

    async Task ToggleAsync() {
        IsSelected = !IsSelected;
        var isRecorded = await _page.SetBlockerAsync(partId: _partId, blockerId: Id, isBlocker: IsSelected);
        if (!isRecorded) IsSelected = !IsSelected;
    }
}
