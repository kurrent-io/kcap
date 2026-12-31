using System.Collections.ObjectModel;

namespace Capacitor.App.ViewModels.Pages.SessionsPage;

public sealed class SessionsPageDateSection(string label) {
    public string Label { get; } = label;
    public ObservableCollection<SessionsPageRow> Rows { get; } = [];
}
