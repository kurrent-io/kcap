using System.Collections.ObjectModel;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

public sealed class WorkItemPageBlockerPicker : ReactiveObject {
    const int SearchableFromCount = 9;

    internal WorkItemPageBlockerPicker(string partId, WorkItemPageViewModel page) {
        Options = CreateOptions(partId, page);
    }

    public ReadOnlyCollection<WorkItemPageBlockerOption> Options { get; }

    public bool IsSearchable => Options.Count >= SearchableFromCount;

    public string SearchText {
        get;
        set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(FilteredOptions));
        }
    } = "";

    public ReadOnlyCollection<WorkItemPageBlockerOption> FilteredOptions =>
        SearchText.Trim() is { Length: > 0 } query
            ? new([.. Options.Where(option => option.Title.Contains(query, StringComparison.OrdinalIgnoreCase))])
            : Options;

    static ReadOnlyCollection<WorkItemPageBlockerOption> CreateOptions(string partId, WorkItemPageViewModel page) =>
        new([.. page.PartDetails
            .Where(candidate => candidate.WorkItemId != partId)
            .Select(candidate => new WorkItemPageBlockerOption(partId, candidate, page))
            .OrderByDescending(option => option.IsSelected)
            .ThenBy(option => option.WouldCreateCycle)]);
}
