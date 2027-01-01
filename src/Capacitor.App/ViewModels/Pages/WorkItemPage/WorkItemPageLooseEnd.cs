using System.Reactive;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

/// Folded to its first lines until it is opened, which shows the rest and what can be done with it.
public sealed class WorkItemPageLooseEnd : ReactiveObject {
    internal WorkItemPageLooseEnd(string looseEndId, string text) {
        LooseEndId = looseEndId;
        Text = text;
        ToggleCommand = ReactiveCommand.Create(() => { IsExpanded = !IsExpanded; });
    }

    public string LooseEndId { get; }
    public string Text { get; }
    public bool IsExpanded { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public ReactiveCommand<Unit, Unit> ToggleCommand { get; }
}
