using Lucide.Avalonia;

namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

public sealed record WorkItemPageStatusOption(WorkStatus Status) {
    public string Label => Status.Label();
    public LucideIconKind Icon => Status.Icon();
}
