using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Capacitor.Cli.Core.Config;
using Capacitor.App.Services;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Telemetry.Catalog;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// A Settings Experimental page: one switch per experimental feature, saved in the store the CLI shares
/// (per profile, or once for the app for a desktop-only feature), with the daemon's own report of whether
/// each took effect.
public sealed class ExperimentalSettingsViewModel : ReactiveObject, IDisposable {
    readonly ExperimentalSettingsStore _store;
    readonly Action? _saved;
    readonly DesktopUsage _usage;
    readonly string _profile;
    readonly CancellationTokenSource _lifetime = new();
    readonly CompositeDisposable _subscriptions = new();
    AttachStatus _attach = new(AttachState.Connecting, null, null);
    DaemonStatusDto? _snapshot;
    string? _saveProblem;
    string? _loggedReadProblem;
    readonly HashSet<string> _saving = new(StringComparer.Ordinal);
    readonly Lock _fingerprintLock = new();
    ExperimentalSettingsFingerprint? _fingerprint;
    long _saveEpoch;
    long _readSequence;
    long _appliedSequence;

    public ExperimentalSettingsViewModel(ExperimentalSettingsStore store, string profile, IDaemonClientService service,
            IReadOnlyList<ExperimentalFeature>? features = null, Action? saved = null, DesktopUsage? usage = null) {
        _store = store;
        _usage = usage ?? DesktopUsage.Off;
        _saved = saved;
        _profile = profile;

        // The switches stay locked until the first read lands; it runs off the UI thread like every other.
        Features = (features ?? ExperimentalFeatures.All)
            .Select(f => new ExperimentalFeatureRowViewModel(f, false, false, SaveAsync))
            .ToList();

        service.Status.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(status => {
            _attach = status;
            if (status.State != AttachState.Connected) _snapshot = null;
            Observe();
        }).DisposeWith(_subscriptions);
        // Re-read with each snapshot, on the thread pool whichever thread emitted it: the CLI or a hand edit
        // can flip a switch while the tab is open. ObserveOn keeps snapshot order, so reads stay in sequence.
        service.Snapshots
            .ObserveOn(TaskPoolScheduler.Default)
            .Select(snapshot => (Snapshot: snapshot, Read: ReadIfChanged()))
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(next => {
                _snapshot = next.Snapshot;
                if (next.Read is { } read) Apply(read);
                Observe();
            }).DisposeWith(_subscriptions);

        Loaded = LoadAsync();
    }

    /// Completes once the store's first read has been applied.
    internal Task Loaded { get; }

    public IReadOnlyList<ExperimentalFeatureRowViewModel> Features { get; }

    /// Why the switches cannot change anything, or why the last change was not kept.
    public string? Problem {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// Null when the store matches the fingerprint of a readable revision or a read in progress.
    internal (ExperimentalSettingsRead Settings, long Epoch, long Sequence)? ReadIfChanged() => Read(onlyIfChanged: true);

    // The sequence is taken with the fingerprint, so it orders reads by the file state each one recorded.
    (ExperimentalSettingsRead Settings, long Epoch, long Sequence)? Read(bool onlyIfChanged) {
        var epoch = Interlocked.Read(ref _saveEpoch);
        var fingerprint = _store.Fingerprint();
        long sequence;
        lock (_fingerprintLock) {
            if (onlyIfChanged && fingerprint == _fingerprint) return null;
            _fingerprint = fingerprint;
            sequence = ++_readSequence;
        }
        var settings = _store.Load(_profile);
        if (!settings.Readable) {
            lock (_fingerprintLock) {
                if (sequence == _readSequence) _fingerprint = null;
            }
        }
        return (settings, epoch, sequence);
    }

    /// A read that a save began or ended after is stale, and a row being saved keeps the value the user
    /// just chose; the next snapshot reads again. A read older than one already applied is dropped: the
    /// fingerprint already matches the newer file, so nothing would read it again.
    internal void Apply((ExperimentalSettingsRead Settings, long Epoch, long Sequence) next) {
        var (read, epoch, sequence) = next;
        if (sequence <= _appliedSequence) return;
        if (epoch != Interlocked.Read(ref _saveEpoch)) {
            lock (_fingerprintLock) _fingerprint = null;
            return;
        }
        _appliedSequence = sequence;
        foreach (var row in Features) {
            if (_saving.Contains(row.Id)) continue;
            row.Load(read.Readable && read.IsOn(row.Feature), read.Readable && read.IsSet(row.Id), read.Readable);
        }
        // The parser's or file system's own words go to the log, once per distinct problem: an unreadable
        // file is read again with every snapshot. The page says what it means and how to get out of it.
        if (read.Problem is { } detail && detail != _loggedReadProblem)
            Console.Error.WriteLine($"kcap: experimental settings unreadable: {detail} ({_store.Path})");
        _loggedReadProblem = read.Problem;
        Problem = read.Problem is null ? _saveProblem : UnreadableProblem(_store.Path);
    }

    internal static string UnreadableProblem(string path) =>
        $"kcap could not read its experimental settings, so these switches cannot be changed. Fix or delete {path}, then try again.";

    // Reads off the UI thread; constructed and saved on it, so each continuation applies back on it. A read that
    // finishes before it is awaited would otherwise apply inside the constructor and unlock the switches early.
    async Task LoadAsync() {
        var read = await Task.Run(() => Read(onlyIfChanged: false))
            .ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.ForceYielding);
        Apply(read!.Value);
    }

    // Connecting, and a connection that has not yet sent a snapshot, say nothing rather than guess.
    void Observe() {
        var running = _attach.State == AttachState.Connected;
        var known = _attach.State == AttachState.Unreachable || (running && _snapshot is not null);
        foreach (var row in Features) row.Observe(running && known, known, _snapshot);
    }

    async Task SaveAsync(ExperimentalFeatureRowViewModel row, bool enabled) {
        _saving.Add(row.Id);
        Interlocked.Increment(ref _saveEpoch);
        try {
            // A refusal means the file is unreadable, which the reload reports and keeps reporting until fixed.
            _saveProblem = null;
            if (!await _store.SetAsync(_profile, row.Id, enabled, _lifetime.Token)) row.Revert(!enabled);
            else if (SettingIds.Experimental(row.Id) is { } setting) _usage.SettingChanged(setting, enabled);
        } catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) {
            return;
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: could not save the experimental setting: {ex.Message}");
            _saveProblem = "Could not save the setting. Try again.";
            row.Revert(!enabled);
        } finally {
            _saving.Remove(row.Id);
            Interlocked.Increment(ref _saveEpoch);
        }
        _saved?.Invoke();

        await LoadAsync();
    }

    public void Dispose() {
        _lifetime.Cancel();
        _subscriptions.Dispose();
        _lifetime.Dispose();
    }
}
