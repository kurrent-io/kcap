using Capacitor.Cli.Core.Harness;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Onboarding;

/// One product whose history the History page found, and whether its sessions are part of the import.
/// Independent of whether the harness records from now on.
public sealed class HistorySourceOption : ReactiveObject {

    /// <paramref name="members"/> are the entry's harnesses that have history here; choosing the option
    /// imports from each of them.
    internal HistorySourceOption(HarnessEntry entry, IReadOnlyList<HarnessId> members, int sessions) {
        Members  = members;
        Label    = entry.Label;
        Sessions = sessions;
    }

    public HarnessId Id => Members[0];
    internal IReadOnlyList<HarnessId> Members { get; }
    public string    Label    { get; }
    public int       Sessions { get; }

    public bool Contains(HarnessId id) => Members.Contains(id);

    public string SignalLine => HistoryStepViewModel.SessionCount(Sessions);

    public string AutomationName => $"Import history from {Label}";

    public bool IsSelected {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = true;
}
