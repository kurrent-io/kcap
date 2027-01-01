using Capacitor.Cli.Core.Config;

namespace Capacitor.App.Services;

/// A desktop-only experimental switch, read from the store whenever a caller asks, so a change made in
/// Settings or by the CLI applies at the next ask. An unchanged file costs one stat. Without a profile it
/// still reads the app-wide choice; until a first readable revision it is the feature's own default.
public sealed class ExperimentalSwitch(ExperimentalSettingsStore store, string? profile, ExperimentalFeature feature) {
    readonly Lock _lock = new();
    ExperimentalSettingsFingerprint? _fingerprint;

    public bool IsOn {
        get {
            var fingerprint = store.Fingerprint();
            lock (_lock) {
                if (fingerprint == _fingerprint) return field;
                var settings = store.Load(profile ?? "");
                // An unreadable revision keeps the last value and is read again at the next ask.
                if (!settings.Readable) return field;
                field = settings.IsOn(feature);
                _fingerprint = fingerprint;
                return field;
            }
        }
    } = feature.OnByDefault;
}
