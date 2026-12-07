using Capacitor.App.Services;
using System.Reactive;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Setup;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Onboarding;

/// One detected harness on the Harnesses page: whether to record it, whether to give it the tools,
/// and how its install went.
public sealed class HarnessRowViewModel : ReactiveObject {
    internal const string CodexConsentNote = "Also opens Codex's sandbox network to kcap, so its skills can reach it.";

    bool               _record;
    bool               _tools;

    /// <paramref name="detected"/> holds the vendor's members found on this machine, in its order; the row
    /// installs for each of them.
    internal HarnessRowViewModel(
            AgentVendor vendor, IReadOnlyList<(HarnessId Id, DetectedAgent Detected)> detected, bool declined,
            Func<HarnessRowViewModel, Task> retry, IObservable<bool> canRetry) {
        Members  = [.. detected.Select(d => d.Id)];
        Label    = vendor.Label;
        Declined = declined;
        static bool FilesOnly(DetectedAgent d) => d is { BinaryFound: false, DesktopAppFound: false };
        SettingsOnly = detected.All(d => FilesOnly(d.Detected));
        var shown = detected.FirstOrDefault(d => !FilesOnly(d.Detected)).Detected ?? detected[0].Detected;
        Signal   = shown.HostApp is { } host ? $"in {host}" : shown.BinaryFound ? "on your PATH" : shown.DesktopAppFound ? "desktop app or its data" : "settings folder only";

        // A settings folder outlives an uninstall and can be written by something else, so it is no
        // consent to record: those rows wait for the user to turn them on.
        _record = !declined && !SettingsOnly;
        _tools  = !declined && !SettingsOnly;

        RetryCommand = ReactiveCommand.CreateFromTask(() => retry(this), canRetry);
    }

    /// The first member found, which decides the row's wording.
    internal HarnessId Id => Members[0];
    internal IReadOnlyList<HarnessId> Members { get; }

    public string Label    { get; }
    public string Signal   { get; }
    public bool   Declined { get; }

    /// Found only by files it left, with no command on PATH and no installed app.
    public bool SettingsOnly { get; }

    public string SignalLine => Declined ? $"{Signal} · you turned this down before" : Signal;

    public bool ToolsBundled => Members.All(HarnessInstallOptions.ToolsBundled);

    public string? ConsentNote => Id == HarnessId.Codex ? CodexConsentNote : null;

    public bool Record {
        get => _record;
        set {
            this.RaiseAndSetIfChanged(ref _record, value);
            if (ToolsBundled) Tools = value;
            this.RaisePropertyChanged(nameof(Selected));
        }
    }

    public bool Tools {
        get => _tools;
        set {
            this.RaiseAndSetIfChanged(ref _tools, value);
            this.RaisePropertyChanged(nameof(Selected));
        }
    }

    public bool Selected => ToInstall.Count > 0;

    public AgentInstallStatus Status {
        get;
        internal set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(Failed));
            this.RaisePropertyChanged(nameof(Succeeded));
            this.RaisePropertyChanged(nameof(Installing));
        }
    } = AgentInstallStatus.NotRun;

    public string? Message {
        get;
        internal set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool Failed     => Status == AgentInstallStatus.Failed;
    public bool Succeeded  => Status == AgentInstallStatus.Succeeded;
    public bool Installing => Status == AgentInstallStatus.Installing;

    public ReactiveCommand<Unit, Unit> RetryCommand { get; }

    /// The members this row's answers install: one that takes no tools of its own follows Record alone.
    internal IReadOnlyList<HarnessId> ToInstall =>
        [.. Members.Where(m => Record || Tools && (HarnessInstallOptions.ToolsBundled(m) || HarnessInstallOptions.OffersTools(m)))];

    /// Each member installed so far, with the options it was installed with. A failed attempt leaves earlier
    /// installs in place, so a retry skips a member whose answers have not changed rather than forgetting it.
    internal OrderedDictionary<HarnessId, string> InstalledWith { get; } = [];

    internal IReadOnlyList<HarnessId> Installed => [.. InstalledWith.Keys];

    internal IReadOnlyList<string> InstallOptionsFor(HarnessId member) =>
        HarnessInstallOptions.For(member, Record, HarnessInstallOptions.OffersTools(member) ? Tools : Record);
}
