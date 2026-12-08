using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Telemetry;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// Settings' Privacy tab: whether this device sends kcap usage data. The switch writes the flag
/// `kcap config set telemetry` writes, so the app and the CLI share it; an environment variable outranks
/// it, a dev build or a CI run sends nothing, and the tab says which.
public sealed class PrivacySettingsViewModel : ReactiveObject, IDisposable {
    /// The switch's own label says what it is, so this skips straight to what is and isn't sent.
    internal const string Summary =
        "Helps us see which features get used and where setup gets stuck. Never includes your prompts, transcripts or "
      + "file names. Linked to your workspace and whoever created it, so it isn't anonymous.";
    internal const string TakesEffectOnRelaunch = "Starts the next time you open the app.";
    internal const string CouldNotSave          = "Couldn't save. Usage data stays off.";
    internal const string ManagedByOrganization = "Managed by your organization.";
    /// In a dev build or CI run, unsetting the variable locks the switch off rather than handing the choice here.
    internal const string DevOrCiEnvOnly        = "Controlled by KCAP_TELEMETRY.";

    readonly CliTelemetry    _telemetry;
    readonly ConfigRoot      _config;
    readonly UsageDataNotice _notice;
    bool    _send;

    public PrivacySettingsViewModel(CliTelemetry telemetry, ConfigRoot config, UsageDataNotice notice) {
        _telemetry = telemetry;
        _config    = config;
        _notice    = notice;
        _notice.TurnedOff += OnTurnedOff;

        // A choice that cannot be read sends nothing, so the switch shows it off; no choice reads as the edition says.
        var decision = TelemetrySettings.Resolve(
            config, TelemetryState.TryRead(config) is { } saved ? saved.Enabled : false, telemetry.Host, telemetry.Unsaved);
        _send      = decision.Enabled;
        // Only kcap's own developers and CI runs meet a dev build or CI lock, so the switch stays off without a note.
        CanChange  = decision.Reason is not (TelemetrySettings.DevBuildReason or TelemetrySettings.CiReason);
        Overridden = decision.Reason switch {
            "KCAP_TELEMETRY" when telemetry.Host.DevBuild || telemetry.Host.Ci => DevOrCiEnvOnly,
            "KCAP_TELEMETRY" or "DO_NOT_TRACK" =>
                $"Controlled by {decision.Reason}. Remove it and reopen kcap to choose here.",
            TelemetrySettings.ManagedReason => ManagedByOrganization,
            _                               => null,
        };
        CanChange &= Overridden is null;
    }

    public string Description => Summary;

    /// Why the switch cannot change anything, or null when it can or when a dev build or CI run locks it.
    public string? Overridden { get; }

    public bool CanChange { get; }

    public string? Hint {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool SendUsageData {
        get => _send;
        set {
            if (!CanChange || value == _send) return;

            if (value) {
                // A facade that is off stays off until the app opens again; only one still waiting for a choice resumes now.
                var saved = TelemetryState.SetEnabled(true, _config);
                // Raised either way: the switch already moved, and an unsaved choice must move it back.
                if (saved) {
                    _send = true;
                    _telemetry.OptedIn(_config);
                }
                this.RaisePropertyChanged();
                Hint = saved ? TakesEffectOnRelaunch : CouldNotSave;
            } else {
                this.RaiseAndSetIfChanged(ref _send, false);
                Hint = UsageDataNotice.TurnOff(_telemetry, _config, _notice) ? null : UsageDataNotice.NotSaved;
            }
        }
    }

    void OnTurnedOff() => this.RaiseAndSetIfChanged(ref _send, false, nameof(SendUsageData));

    public void Dispose() => _notice.TurnedOff -= OnTurnedOff;
}
