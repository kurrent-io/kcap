using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Onboarding;

/// One segment in the onboarding step progress bar, updated in place so segment transitions stay intact.
public sealed class StepProgressItem : ReactiveObject {
    public StepProgressItem(bool completed, bool current) {
        Completed = completed;
        Current = current;
    }

    public bool Completed {
        get;
        internal set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool Current {
        get;
        internal set => this.RaiseAndSetIfChanged(ref field, value);
    }
}
