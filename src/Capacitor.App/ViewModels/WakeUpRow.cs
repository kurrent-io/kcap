using Capacitor.App.Services;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// One pending wake-up in the composer strip, kept across re-reads by its id.
public sealed class WakeUpRow(Guid wakeUpId) : ReactiveObject {
    public Guid WakeUpId { get; } = wakeUpId;
    public string TimeText { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public string Summary { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public string Prompt { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public string StateText { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";

    internal void Present(SessionWakeUps wakeUps, PendingWakeUp item, TimeProvider time) {
        TimeText = WakeUpText.TimeOf(item, time);
        Summary = WakeUpText.Summary(item.Prompt);
        Prompt = item.Prompt;
        StateText = WakeUpText.RowState(wakeUps, item, time.GetUtcNow());
    }
}
