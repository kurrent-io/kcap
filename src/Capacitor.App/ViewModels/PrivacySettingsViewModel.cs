using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Telemetry;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// Settings' Privacy tab: whether this device sends kcap usage data. The switch writes the flag
/// `kcap config set telemetry` writes, so the app and the CLI share it; an environment variable outranks
/// it, a dev build or a CI run sends nothing, and the tab says which.
public sealed class PrivacySettingsViewModel : ReactiveObject, IDisposable {
    internal const string TakesEffectOnRelaunch = "Usage data starts again the next time the app opens.";
    internal const string CouldNotSave          = "Could not save this choice.";
    internal const string ManagedByOrganization = "Your organization manages this setting.";
    internal const string DevBuildOff           =
        "This is a development build of kcap, so it sends no usage data. Set KCAP_TELEMETRY=1 where kcap starts to send it.";
    internal const string CiOff                 =
        "kcap is running in CI, so it sends no usage data. Set KCAP_TELEMETRY=1 where kcap starts to send it.";
    internal const string DevBuildEnvOnly       =
        "KCAP_TELEMETRY is set where kcap was started, so it decides this. This is a development build of kcap, so without it no usage data is sent.";
    internal const string CiEnvOnly             =
        "KCAP_TELEMETRY is set where kcap was started, so it decides this. kcap is running in CI, so without it no usage data is sent.";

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
        Overridden = decision.Reason switch {
            // Unset in a dev build or CI run, the switch stays locked off, so it is the only way to send.
            "KCAP_TELEMETRY" when telemetry.Host.DevBuild => DevBuildEnvOnly,
            "KCAP_TELEMETRY" when telemetry.Host.Ci       => CiEnvOnly,
            "KCAP_TELEMETRY" or "DO_NOT_TRACK" =>
                $"{decision.Reason} is set where kcap was started, so it decides this. Unset it and relaunch kcap to choose here.",
            TelemetrySettings.ManagedReason  => ManagedByOrganization,
            TelemetrySettings.DevBuildReason => DevBuildOff,
            TelemetrySettings.CiReason       => CiOff,
            _                                => null,
        };
    }

    public string Description => UsageDataNotice.Text;

    /// Why the switch cannot change anything, or null when it can.
    public string? Overridden { get; }

    public bool CanChange => Overridden is null;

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
