using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalEdition;

namespace Capacitor.App.Services.LocalSetup;

/// <summary>
/// One `kcap local fetch --json` at a time, started while the edition page offers the local edition so the install
/// finds the bundle already in the CLI's cache. Another edition cancels it and choosing local again starts it over,
/// because the edition page can be returned to. A failed fetch is not retried: the install downloads whatever the
/// cache lacks.
/// </summary>
public sealed class LocalBundlePrefetch(Func<IKcapCli> cli, CancellationToken lifetime) {
    /// What `kcap local fetch` exits with when the bundle's manifest answered 404.
    public const int NotPublishedExit = 4;

    readonly Lock _lock = new();
    CancellationTokenSource? _interrupt;
    bool _started;
    volatile bool _notPublished;
    LocalSetupLine? _announcedDownload;

    /// Each stdout line the fetch prints, raised on the thread that read it.
    public event Action<LocalSetupLine>? Line;

    /// Raised once, on the thread that read the fetch's result, when it found no bundle published for this version.
    public event Action? NotPublishedFound;

    public bool Started {
        get {
            lock (_lock) return _started;
        }
    }

    public bool Running => !Completion.IsCompleted;

    /// The fetch found no bundle published for this version. A network failure or an interrupted fetch never sets it.
    public bool NotPublished => _notPublished;

    /// The download the fetch last announced, so an install starting after it keeps showing that download
    /// instead of four waiting rows. Null until it prints one.
    public LocalSetupLine? AnnouncedDownload => Volatile.Read(ref _announcedDownload);

    /// Completes once the fetch has exited, however it ended; never faults.
    public Task Completion { get; private set; } = Task.CompletedTask;

    /// Spawns the fetch the first time it is called, and again after a cancel; every other call does nothing.
    public void Start() {
        lock (_lock) {
            var cancelled = _interrupt is { IsCancellationRequested: true };
            if (_started && !cancelled) return;
            // A cancelled run still holds archive.partial, which Windows refuses a second writer: the replacement
            // fetch waits for it to exit rather than racing it and failing the cache step setup needs.
            var ended = Completion;
            if (cancelled) {
                // Only the announcement the cancelled run made is stale: the new fetch announces its own.
                Volatile.Write(ref _announcedDownload, null);
                _notPublished = false;
            }
            _started = true;
            var interrupt = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            _interrupt  = interrupt;
            Completion = Task.Run(async () => {
                await ended.ConfigureAwait(false);
                await RunAsync(interrupt.Token).ConfigureAwait(false);
            }, CancellationToken.None);
        }
    }

    /// Asks a running fetch to stop. <see cref="Start"/> starts a fresh one when the local edition is chosen back.
    public void Cancel() {
        lock (_lock) {
            if (_interrupt is { IsCancellationRequested: false } interrupt) interrupt.Cancel();
        }
    }

    async Task RunAsync(CancellationToken interrupt) {
        var notPublished = false;
        try {
            var result = await cli().LocalFetchAsync(line => {
                // A run being cancelled must not announce over a fresh one started for the choice that replaced it.
                if (interrupt.IsCancellationRequested) return;
                if (line.Kind != ProcessStreamKind.Stdout || LocalSetupLine.Parse(line.Text) is not { } parsed) return;

                if (parsed.Event == "failed" && parsed.Root.Str("code") == LocalInstallFailureCode.BundleNotPublished.Wire()) notPublished = true;
                if (parsed.Event is "downloading" or "download_progress") Volatile.Write(ref _announcedDownload, parsed);
                Line?.Invoke(parsed);
            }, interrupt).ConfigureAwait(false);
            if (result.ExitCode != 0 && !interrupt.IsCancellationRequested)
                Console.Error.WriteLine($"kcap app: fetching the local bundle ahead of the install stopped (exit {result.ExitCode}).");
            if ((notPublished || result.ExitCode == NotPublishedExit) && !interrupt.IsCancellationRequested) {
                _notPublished = true;
                NotPublishedFound?.Invoke();
            }
        } catch (OperationCanceledException) when (interrupt.IsCancellationRequested) {
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap app: fetching the local bundle ahead of the install failed: {ex.Message}");
        }
    }
}
