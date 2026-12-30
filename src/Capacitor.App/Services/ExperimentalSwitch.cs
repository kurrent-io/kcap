using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using Capacitor.Cli.Core.Config;

namespace Capacitor.App.Services;

/// A desktop-only experimental switch, read from the store whenever a caller asks, so a change made in
/// Settings or by the CLI applies at the next ask. An unchanged file costs one stat. Without a profile, or
/// until a first readable revision, it is the feature's own default.
public sealed class ExperimentalSwitch(ExperimentalSettingsStore store, string? profile, ExperimentalFeature feature) {
    readonly Lock _lock = new();
    ExperimentalSettingsFingerprint? _fingerprint;

    /// Signals each <paramref name="mayChange"/> on which <paramref name="read"/> differs from
    /// <paramref name="shown"/>, the switch as its consumer last applied it. Comparing with an earlier
    /// read instead would miss a change the consumer picked up some other way and then saw undone.
    /// Reads run on <paramref name="worker"/>: a changed file is read and parsed, which must not hold
    /// up a window gaining focus.
    public static IObservable<Unit> Flips(Func<bool> read, Func<bool> shown, IObservable<Unit> mayChange, IScheduler worker) =>
        mayChange
            .ObserveOn(worker)
            .Where(_ => read() != shown())
            .Select(_ => Unit.Default);

    public bool IsOn {
        get {
            if (string.IsNullOrEmpty(profile)) return feature.OnByDefault;
            var fingerprint = store.Fingerprint();
            lock (_lock) {
                if (fingerprint == _fingerprint) return field;
                var settings = store.Load(profile);
                // An unreadable revision keeps the last value and is read again at the next ask.
                if (!settings.Readable) return field;
                field = settings.IsOn(feature);
                _fingerprint = fingerprint;
                return field;
            }
        }
    } = feature.OnByDefault;
}
