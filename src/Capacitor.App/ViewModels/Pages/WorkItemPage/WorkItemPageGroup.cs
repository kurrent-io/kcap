using System.Collections.ObjectModel;
using System.Reactive;
using Lucide.Avalonia;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

public abstract class WorkItemPageGroup : ReactiveObject {
    readonly WorkItemPagePreferences _preferences;
    readonly bool _expandedByDefault;

    private protected WorkItemPageGroup(string key, string label, LucideIconKind icon, bool expandedByDefault, WorkItemPageViewModel page) {
        _preferences = page.Preferences;
        _expandedByDefault = expandedByDefault;

        Key = key;
        Label = label;
        Icon = icon;
        IsExpanded = _preferences.IsGroupExpanded(key, expandedByDefault);
        ToggleCommand = ReactiveCommand.Create(ToggleExpanded);
    }

    public string Key { get; }

    public string Label { get; }

    public string Heading => Label.ToUpperInvariant();

    public LucideIconKind Icon { get; }

    public abstract int Count { get; }

    public bool IsExpanded { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public ReactiveCommand<Unit, Unit> ToggleCommand { get; }

    void ToggleExpanded() {
        IsExpanded = !IsExpanded;
        _preferences.SetGroupExpanded(Key, IsExpanded, _expandedByDefault);
    }
}

public sealed class WorkItemPageStatusGroup : WorkItemPageGroup {
    internal WorkItemPageStatusGroup(WorkStatus status, ReadOnlyCollection<WorkItemPagePart> parts, WorkItemPageViewModel page)
        : base(status.Wire(), status.Label(), status.Icon(), WorkItemPagePreferences.IsExpandedByDefault(status), page) {
        Status = status;
        Parts = parts;
        IsComposing = page.Composing == status;
    }

    public WorkStatus Status { get; }

    public ReadOnlyCollection<WorkItemPagePart> Parts { get; }

    public bool IsComposing { get; }

    public override int Count => Parts.Count;
}

public sealed class WorkItemPageLooseEndsGroup : WorkItemPageGroup {
    internal WorkItemPageLooseEndsGroup(ReadOnlyCollection<WorkItemPageLooseEnd> looseEnds, WorkItemPageViewModel page)
        : base("loose_ends", "Loose ends", LucideIconKind.Flag, expandedByDefault: true, page) {
        LooseEnds = looseEnds;
    }

    public ReadOnlyCollection<WorkItemPageLooseEnd> LooseEnds { get; }

    public override int Count => LooseEnds.Count;
}

public sealed class WorkItemPageOtherSessionsGroup : WorkItemPageGroup {
    internal WorkItemPageOtherSessionsGroup(ReadOnlyCollection<WorkItemPageSession> sessions, WorkItemPageViewModel page)
        : base("on_work_item", "Other sessions", LucideIconKind.MessagesSquare, expandedByDefault: true, page) {
        Sessions = sessions;
    }

    public ReadOnlyCollection<WorkItemPageSession> Sessions { get; }

    public override int Count => Sessions.Count;
}
