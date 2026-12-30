using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.ViewModels.Onboarding;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Telemetry.Catalog;

namespace Capacitor.App.Services.Onboarding;

/// <summary>The desktop wizard's own funnel: the pages it shows, how its daemon settles, and how it closes.
/// The start, edition, install and sign-in events come from the code that owns those moments.</summary>
static class WizardFunnel {
    /// <param name="daemon">The enabler's state. Watched past the close, since the enabler can finish after it.</param>
    /// <param name="finish">The edition the wizard ended on and how many agents it connected, read at the close.</param>
    /// <returns>What to dispose when the wizard closes: the page subscription and the close handler.</returns>
    public static IDisposable Attach(
            OnboardingViewModel wizard, SetupFunnel funnel, IObservable<WizardDaemonState> daemon,
            Func<(TelemetryEdition Edition, int AgentsConfigured)> finish) {
        var closed = new BehaviorSubject<bool>(false);

        void Closed() {
            var step = wizard.Current.Id;
            var (edition, agents) = Safely(finish);
            funnel.Finished(
                step == WizardStepId.Done ? EventResult.Success : EventResult.Cancelled, edition, Step(step), agents);
            closed.OnNext(true);
        }

        wizard.CloseRequested += Closed;

        // Satisfied counts whenever it comes; an unsatisfied enabler that ran counts once the wizard has closed
        // and the enabler is idle.
        daemon.Scan((Ran: false, State: default(WizardDaemonState)), (acc, d) => (acc.Ran || d.Busy, d))
            .CombineLatest(closed, (d, isClosed) =>
                d.State.Satisfied                                 ? (Result: EventResult.Success, d.State)
              : isClosed && d is { Ran: true, State.Busy: false } ? (Result: EventResult.Error, d.State)
              : ((EventResult Result, WizardDaemonState State)?)null)
            .Where(settled => settled is not null)
            .Take(1)
            .Subscribe(settled => {
                var (result, state) = settled!.Value;
                funnel.DaemonFinished(
                    result, state.Row == DaemonRow.AlreadyEnabled, result == EventResult.Success ? null : ErrorKind(state.Row));
            });

        var firstShown = FirstShown(wizard);
        int? previous  = null;

        return new CompositeDisposable(
            wizard.WhenAnyValue(x => x.Current).Select(step => step.Id).DistinctUntilChanged()
                .Subscribe(id => {
                    var index = IndexOf(wizard, id);
                    var entry = previous is null && index != firstShown ? StepEntry.Restore : StepEntry.Nav;
                    var direction = previous is { } p && index < p ? StepDirection.Back : StepDirection.Forward;
                    previous = index;
                    funnel.StepViewed(Step(id), entry, direction);
                }),
            Disposable.Create(() => wizard.CloseRequested -= Closed));
    }

    internal static SetupStep Step(WizardStepId id) => id switch {
        WizardStepId.Edition      => SetupStep.Edition,
        WizardStepId.Install      => SetupStep.Install,
        WizardStepId.SignIn       => SetupStep.SignIn,
        WizardStepId.Harnesses    => SetupStep.Harnesses,
        WizardStepId.Intelligence => SetupStep.Intelligence,
        WizardStepId.Import       => SetupStep.Import,
        WizardStepId.Privacy      => SetupStep.Privacy,
        WizardStepId.Done         => SetupStep.Done,
        _                         => SetupStep.Other,
    };

    internal static DaemonErrorKind ErrorKind(DaemonRow row) => row switch {
        DaemonRow.CliMissing             => DaemonErrorKind.CliMissing,
        DaemonRow.RequiresSignIn         => DaemonErrorKind.RequiresSignIn,
        DaemonRow.NoServerConfigured     => DaemonErrorKind.NoServerConfigured,
        DaemonRow.BinaryUnresolved       => DaemonErrorKind.BinaryUnresolved,
        DaemonRow.StatusUnknown          => DaemonErrorKind.StatusUnknown,
        DaemonRow.TransactionActive      => DaemonErrorKind.TransactionActive,
        DaemonRow.OwnedIdentityMismatch
            or DaemonRow.ManualIdentityMatch
            or DaemonRow.ManualIdentityMismatch => DaemonErrorKind.IdentityMismatch,
        DaemonRow.OrphanLabel            => DaemonErrorKind.OrphanLabel,
        DaemonRow.StaleMarker            => DaemonErrorKind.StaleMarker,
        DaemonRow.RunningUnconfirmed     => DaemonErrorKind.RunningUnconfirmed,
        DaemonRow.Stopped                => DaemonErrorKind.Stopped,
        DaemonRow.NotInstalled           => DaemonErrorKind.NotInstalled,
        _                                => DaemonErrorKind.Other,
    };

    /// The page a run opens on when nothing sends it elsewhere.
    static int FirstShown(OnboardingViewModel wizard) {
        var index = 0;
        while (index < wizard.Steps.Count - 1 && wizard.Steps[index].PassThrough) index++;
        return index;
    }

    static int IndexOf(OnboardingViewModel wizard, WizardStepId id) {
        for (var i = 0; i < wizard.Steps.Count; i++)
            if (wizard.Steps[i].Id == id) return i;
        return -1;
    }

    static (TelemetryEdition, int) Safely(Func<(TelemetryEdition, int)> finish) {
        try {
            return finish();
        } catch {
            return (TelemetryEdition.None, 0);
        }
    }
}
