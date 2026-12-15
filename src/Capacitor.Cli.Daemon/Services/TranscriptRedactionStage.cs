using System.Threading.Channels;
using Capacitor.Cli.Core;
using Capacitor.Cli.Recording.Capture;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// The one place a hosted runtime's envelopes are redacted. It reads the runtime's channel in order, redacts each
/// envelope once, records it in the journal and hands it to the forwarder through <see cref="Envelopes"/>, so the
/// local record and the server see the same redacted stream.
/// </summary>
/// <remarks>
/// A canonical envelope whose redaction runs out of time is held and retried under a longer budget, and nothing
/// behind it moves until it is redacted: the runtime's own channel absorbs what arrives meanwhile, under that
/// runtime's overflow policy. Once <see cref="DrainAsync"/> starts there is no later to retry in, so a held
/// envelope is withheld instead. An ephemeral is never held: the item's canonical envelope carries its content.
/// </remarks>
internal sealed class TranscriptRedactionStage {
    internal const int Capacity = 2000;

    readonly ChannelReader<AcpEventEnvelope> _source;
    readonly Channel<AcpEventEnvelope>       _output;
    readonly TranscriptJournal?              _journal;
    readonly ILogger                         _logger;
    readonly TimeProvider                    _time;
    readonly Func<AcpEventEnvelope, RedactionBudget, AcpEventEnvelope?> _redact;
    readonly TaskCompletionSource            _draining = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly bool                            _lossless;
    bool                                     _warnedDrop;

    /// <param name="lossless">The runtime blocks rather than drops when its channel is full, so this stage
    /// does the same toward the forwarder; otherwise the oldest undelivered envelope gives way.</param>
    /// <param name="redact">Test-only: replaces <see cref="AcpEnvelopeRedaction.TryRedact"/>.</param>
    public TranscriptRedactionStage(
            ChannelReader<AcpEventEnvelope> source,
            bool                            lossless,
            TranscriptJournal?              journal,
            ILogger                         logger,
            TimeProvider                    time,
            int                             capacity = Capacity,
            Func<AcpEventEnvelope, RedactionBudget, AcpEventEnvelope?>? redact = null) {
        _source   = source;
        _lossless = lossless;
        _journal  = journal;
        _logger   = logger;
        _time     = time;
        _redact   = redact ?? AcpEnvelopeRedaction.TryRedact;
        _output   = Channel.CreateBounded<AcpEventEnvelope>(
            new BoundedChannelOptions(capacity) {
                SingleReader = true, SingleWriter = true,
                FullMode     = lossless ? BoundedChannelFullMode.Wait : BoundedChannelFullMode.DropOldest },
            itemDropped: _ => WarnDropped(capacity));
        Completion = Task.Run(PumpAsync);
    }

    /// <summary>The redacted stream, in the runtime's order, for the forwarder.</summary>
    public ChannelReader<AcpEventEnvelope> Envelopes => _output.Reader;

    /// <summary>Completes once the runtime's channel is completed and everything in it has been handed on.</summary>
    public Task Completion { get; }

    /// <summary>
    /// Stops holding and waits up to <paramref name="grace"/> for the stage to hand on what the runtime's channel
    /// still holds. Call it after the runtime has completed its channel and before the journal is completed.
    /// </summary>
    public async Task<bool> DrainAsync(TimeSpan grace) {
        _draining.TrySetResult();

        // Wall-clock, as the journal's own grace: a test clock advancing is not the stage making progress.
        return await Completion.FinishedWithinAsync(grace, TimeProvider.System).ConfigureAwait(false);
    }

    async Task PumpAsync() {
        try {
            var available = new List<AcpEventEnvelope>();

            while (await _source.WaitToReadAsync().ConfigureAwait(false)) {
                available.Clear();
                while (_source.TryRead(out var raw)) available.Add(raw);

                // The forwarder would drop these unsent and the journal keeps no ephemeral, so none is worth redacting.
                foreach (var raw in AcpTranscriptForwarder.DropSupersededEphemerals(available)) {
                    if (raw.Ephemeral && AcpTranscriptForwarder.EstimateBytes(raw) > AcpTranscriptForwarder.DefaultMaxBatchBytes) continue;
                    if (await RedactAsync(raw).ConfigureAwait(false) is not { } redacted) continue;

                    _journal?.Record(redacted);
                    await DeliverAsync(redacted).ConfigureAwait(false);
                }
            }
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Transcript redaction stopped; envelopes after this point are neither recorded nor forwarded");
        } finally {
            _output.Writer.TryComplete();
        }
    }

    async Task<AcpEventEnvelope?> RedactAsync(AcpEventEnvelope raw) {
        for (var attempt = 1; ; attempt++) {
            AcpEventEnvelope? redacted;

            try {
                redacted = _redact(raw, new RedactionBudget(_time, HeldLineRedaction.BudgetFor(attempt)));
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Transcript redaction failed on a {Kind} envelope; its text is withheld", raw.Kind);
                return AcpEnvelopeRedaction.Withheld(raw);
            }

            if (redacted is not null) {
                if (attempt > 1) _logger.LogInformation("Held {Kind} envelope redacted on attempt {Attempt}", raw.Kind, attempt);
                return redacted;
            }

            if (raw.Ephemeral) return null;

            if (_draining.Task.IsCompleted) {
                _logger.LogWarning("Held {Kind} envelope still unredacted at shutdown after {Attempts} attempts; its text is withheld", raw.Kind, attempt);
                return AcpEnvelopeRedaction.Withheld(raw);
            }

            var delay = DelayAfter(attempt);
            _logger.LogInformation("Holding a {Kind} envelope: redaction ran out of time on attempt {Attempt}; next in {Delay}", raw.Kind, attempt, delay);

            // A drain cuts the wait short, and the next attempt is the last.
            try {
                await _draining.Task.WaitAsync(delay, _time).ConfigureAwait(false);
            } catch (TimeoutException) { }
        }
    }

    async ValueTask DeliverAsync(AcpEventEnvelope envelope) {
        if (!_lossless || envelope.Ephemeral) {
            _output.Writer.TryWrite(envelope);
            return;
        }

        // Draining: nothing may be reading any more, so a full channel drops rather than waits.
        while (!_output.Writer.TryWrite(envelope)) {
            var room = _output.Writer.WaitToWriteAsync().AsTask();
            if (await Task.WhenAny(room, _draining.Task).ConfigureAwait(false) != room || !await room.ConfigureAwait(false)) return;
        }
    }

    void WarnDropped(int capacity) {
        if (_warnedDrop) return;
        _warnedDrop = true;
        _logger.LogWarning("Transcript channel full (capacity={Capacity}): the oldest undelivered envelope gives way; the forwarder is likely stalled", capacity);
    }

    // Shorter than the recorder's: a live agent's channel fills behind a hold, where a file waits for free.
    internal static TimeSpan DelayAfter(int attempt) => HeldLineRedaction.Doubling(attempt, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
}
