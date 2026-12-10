using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Telemetry.Catalog;
using ReactiveUI.Reactive;

namespace Capacitor.App.Services.LocalSetup;

/// <summary>
/// Owns the one `kcap setup --local` child for the app's lifetime, beyond the wizard page that
/// started it. Lines and the settled outcome reach the UI through <c>post</c>, in order, so the
/// outcome is always decided after every line the child printed has been applied.
/// </summary>
/// <param name="prefetch">The app's bundle prefetch; a run waits for one still downloading rather than download beside it.</param>
/// <param name="settlesUnpublished">
/// Settles a run without spawning setup once the prefetch found no bundle, unless an unfinished setup may need none:
/// Windows setup can reach its service step, and its administrator prompt, before it looks for the bundle itself.
/// </param>
public sealed class LocalInstallController(
        Func<IKcapCli> cli, LocalRoot root, Func<bool> committedLocal, Action<Action> post, SetupFunnel funnel,
        LocalBundlePrefetch? prefetch = null, bool settlesUnpublished = false, TimeProvider? time = null)
    : ReactiveObject {
    readonly TimeProvider _time = time ?? TimeProvider.System;
    CancellationTokenSource? _interrupt;
    TaskCompletionSource  _exited = CompletedSource();
    int  _attempts;
    long _attemptStartedAt;

    public LocalSetupProgress Progress {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = new();

    public bool Running {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public LocalInstallOutcome? Outcome {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// Raised once per run, through <c>post</c>, with the durable state the outcome was decided from,
    /// before <see cref="Outcome"/> and <see cref="Running"/> change: anything restated by those
    /// changes reads state that is already current.
    public event Action<LocalSetupSnapshot>? Settling;

    /// Raised once per run, through <c>post</c>, after <see cref="Outcome"/> is set.
    public event Action<LocalInstallOutcome>? Settled;

    /// What the last run was told about search by meaning; a retry tells the next one the same.
    public LocalEmbeddingChoice? Embeddings { get; private set; }

    /// Whether a retry asks for the Windows service; once a run has gone ahead without it, none asks again.
    public bool WindowsService { get; private set; }

    /// Spawns the child and returns; a no-op while a run is in flight.
    public Task StartAsync(LocalEmbeddingChoice embeddings, CancellationToken ct, bool windowsService = false) {
        if (Running) return Task.CompletedTask;

        Embeddings     = embeddings;
        WindowsService = windowsService;
        var progress = new LocalSetupProgress(embeddings);
        // Started before this run: the download it is doing is this page's first state, not four waiting rows.
        if (prefetch is { Started: true } announcing) progress.AnnounceDownload(announcing.AnnouncedDownload);
        var interrupt = new CancellationTokenSource();
        _interrupt = interrupt;
        _exited    = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Progress   = progress;
        Outcome    = null;
        Running    = true;

        BeginAttempt();
        _ = RunAsync(embeddings, windowsService, progress, interrupt.Token, _exited, ct);

        return Task.CompletedTask;
    }

    public Task RetryAsync(CancellationToken ct) {
        if (Running) return Task.CompletedTask;

        return StartAsync(Embeddings ?? LocalEmbeddingChoice.Recommended(LocalEmbeddingChoice.Builtin), ct, WindowsService);
    }

    /// Settles a refusal decided before any child would start, through the same path a run's failure takes.
    public void Refuse(string code, string message) {
        if (Running) return;

        BeginAttempt();
        var durable = Durable();
        Publish(new LocalInstallOutcome.Failed(code, message, LocalInstallAffordance.Permanent, durable.Pending || durable.CommittedLocal),
            durable, code, quitting: false, _exited);
    }

    /// Forgets a failure the installer refused before changing anything, so the page can check again and start a fresh run.
    public void Forget() {
        if (Running || Outcome is not LocalInstallOutcome.Failed) return;

        Progress = new LocalSetupProgress();
        Outcome  = null;
    }

    /// Asks the child to stop and clean up. Every request after the first reuses it.
    public void Interrupt() {
        if (Running) _interrupt?.Cancel();
    }

    /// Interrupts a running child and completes once its outcome has settled.
    public Task SettleAsync() {
        Interrupt();
        return _exited.Task;
    }

    async Task RunAsync(
            LocalEmbeddingChoice embeddings, bool windowsService, LocalSetupProgress progress, CancellationToken interrupt,
            TaskCompletionSource exited, CancellationToken ct) {
        var kcap = cli();
        var unexplained = kcap.CliPath is null ? "cli_missing" : "no_failure_line";
        StreamingResult result;
        try {
            var waited = await AwaitPrefetchAsync(progress, interrupt).ConfigureAwait(false);
            var unpublished = waited && settlesUnpublished && prefetch is { NotPublished: true }
                           && !await Task.Run(() => LocalSetupState.Pending(root)).ConfigureAwait(false);
            if (!waited || unpublished && interrupt.IsCancellationRequested) {
                post(() => progress.Apply(CancelledLine));
                result = new StreamingResult(130, false, []);
            } else if (unpublished) {
                post(() => progress.Apply(NotPublishedLine));
                result = new StreamingResult(LocalBundlePrefetch.NotPublishedExit, false, []);
            } else {
                result = await kcap.SetupLocalAsync(embeddings, line => {
                    if (line.Kind != ProcessStreamKind.Stdout || LocalSetupLine.Parse(line.Text) is not { } parsed) return;

                    post(() => Apply(progress, parsed));
                }, interrupt, ct, windowsService).ConfigureAwait(false);
            }
        } catch (Exception ex) {
            result = new StreamingResult(-1, false, [new StreamedLine(ProcessStreamKind.Stderr, ex.Message)]);
            unexplained = "spawn_failed";
        }

        post(() => Finish(progress, result, unexplained, ct.IsCancellationRequested, exited));
    }

    static readonly LocalSetupLine CancelledLine =
        LocalSetupLine.Parse("""{"v":1,"event":"failed","code":"cancelled","message":"The install was cancelled."}""")!;

    static readonly LocalSetupLine NotPublishedLine = LocalSetupLine.Parse(
        """{"v":1,"event":"failed","code":"bundle_not_published","message":"No local edition bundle is published for this version."}""")!;

    /// A fetch still downloading is waited out, its download shown as this run's; false when the run was interrupted first.
    async Task<bool> AwaitPrefetchAsync(LocalSetupProgress progress, CancellationToken interrupt) {
        if (prefetch is not { Running: true } fetching) return true;

        void Forward(LocalSetupLine line) {
            if (line.Event is "downloading" or "download_progress") post(() => progress.Apply(line));
        }
        fetching.Line += Forward;
        try {
            await fetching.Completion.WaitAsync(interrupt).ConfigureAwait(false);
            return true;
        } catch (OperationCanceledException) when (interrupt.IsCancellationRequested) {
            fetching.Cancel();
            return false;
        } finally {
            fetching.Line -= Forward;
        }
    }

    void Apply(LocalSetupProgress progress, LocalSetupLine line) {
        progress.Apply(line);
        if (line.Event is not ("windows_service_declined" or "windows_service_unavailable")) return;

        // A retry of this install does not raise the prompt again; Settings keeps the explicit action.
        WindowsService = false;
    }

    void Finish(
            LocalSetupProgress progress, StreamingResult result, string unexplained, bool quitting,
            TaskCompletionSource exited) {
        var durable = Durable();
        // A run that never reached the CLI prints no failed line, so the page would show an unexplained stop:
        // what the app saw is the only cause there is, and retrying alone would fail the same way.
        var cause = progress is { FailedCode: null, FailedMessage: null } && unexplained is "cli_missing" or "spawn_failed"
            ? unexplained
            : null;
        var outcome = LocalInstallOutcome.Settle(progress, result.ExitCode, durable.Pending || durable.CommittedLocal);
        if (outcome is LocalInstallOutcome.Failed failed) {
            // Without a failed line the stderr tail is the only account of why the child stopped.
            if (progress is { FailedCode: null, FailedMessage: null } && StderrTail.Text(result) is { } stderr)
                outcome = failed with { Message = stderr };
            if (cause is not null && outcome is LocalInstallOutcome.Failed unstarted) outcome = unstarted with { Code = cause };
            progress.Halt();
        }

        Publish(outcome, durable, unexplained, quitting, exited);
    }

    void Publish(LocalInstallOutcome outcome, LocalSetupSnapshot durable, string unexplained, bool quitting, TaskCompletionSource exited) {
        Settling?.Invoke(durable);
        _interrupt = null;
        Outcome    = outcome;
        Running    = false;

        var elapsed = _time.GetElapsedTime(_attemptStartedAt);
        switch (outcome) {
            case LocalInstallOutcome.Installed installed:
                funnel.LocalInstallFinished(
                    EventResult.Success, LocalInstallPlans.From(installed.Plan), null,
                    durable.Pending || durable.CommittedLocal, _attempts, elapsed);
                break;
            // A run the app's own quit stopped is not an install failure.
            case LocalInstallOutcome.Failed f when !quitting:
                Console.Error.WriteLine($"kcap: local installation failed ({f.Code}): {f.Message}");
                var code      = f.Code ?? unexplained;
                var cancelled = code == LocalInstallFailureCode.Cancelled.Wire();
                funnel.LocalInstallFinished(
                    cancelled ? EventResult.Cancelled : EventResult.Error,
                    null, cancelled ? null : LocalInstallErrors.From(code), f.LockedToLocal, _attempts, elapsed);
                break;
        }

        try {
            Settled?.Invoke(outcome);
        } finally {
            exited.TrySetResult();
        }
    }

    LocalSetupSnapshot Durable() => new(LocalSetupState.Pending(root), committedLocal());

    void BeginAttempt() {
        _attempts++;
        _attemptStartedAt = _time.GetTimestamp();
    }

    static TaskCompletionSource CompletedSource() {
        var source = new TaskCompletionSource();
        source.SetResult();
        return source;
    }
}
