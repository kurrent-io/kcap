using System.Threading.Channels;
using Capacitor.Cli.Core;
using Capacitor.Cli.Recording.Capture;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// The one place a hosted runtime's envelopes are redacted. It reads the runtime's channel in order, redacts each
/// envelope once, records it in the journal, shows it to the live replies and hands it to the forwarder through
/// <see cref="Envelopes"/>, so the local record, the local chat and the server see the same redacted stream.
/// </summary>
/// <remarks>
/// A canonical envelope whose redaction runs out of time is held and retried under a longer budget, and nothing
/// behind it moves until it is redacted: the runtime's own channel absorbs what arrives meanwhile, under that
/// runtime's overflow policy, and what it drops is noted in the journal as a gap. Once <see cref="StopHolding"/>
/// runs there is no later to retry in, so a held envelope is withheld instead. An ephemeral is never held: the
/// item's canonical envelope carries its content.
/// </remarks>
internal sealed class TranscriptRedactionStage {
    internal const int Capacity = 2000;

    readonly ChannelReader<AcpEventEnvelope> _source;
    readonly Channel<AcpEventEnvelope>       _output;
    readonly TranscriptJournal?              _journal;
    readonly ILogger                         _logger;
    readonly TimeProvider                    _time;
    readonly Func<AcpEventEnvelope, RedactionBudget, AcpEventEnvelope?> _redact;
    readonly Func<int>                       _droppedUpstream;
    readonly LiveReplies?                    _liveReplies;
    readonly TaskCompletionSource            _stopHolding   = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource            _forwarderGone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Lock                            _journalGate   = new();
    readonly Queue<(long After, AcpEventEnvelope Envelope)> _local = new();
    readonly bool                            _lossless;
    int                                      _notedUpstream;
    int                                      _unrecorded;
    long                                     _read;
    long                                     _handled;
    bool                                     _abandoned;
    bool                                     _closed;
    bool                                     _warnedDrop;
    volatile bool                            _unforwarded;

    /// <param name="lossless">The runtime blocks rather than drops when its channel is full, so this stage
    /// does the same toward the forwarder; otherwise the oldest undelivered envelope gives way.</param>
    /// <param name="droppedUpstream">How many canonical envelopes the runtime's channel has dropped so far.</param>
    /// <param name="redact">Test-only: replaces <see cref="AcpEnvelopeRedaction.TryRedact"/>.</param>
    public TranscriptRedactionStage(
            ChannelReader<AcpEventEnvelope> source,
            bool                            lossless,
            TranscriptJournal?              journal,
            ILogger                         logger,
            TimeProvider                    time,
            Func<int>?                      droppedUpstream = null,
            int                             capacity = Capacity,
            LiveReplies?                    liveReplies = null,
            Func<AcpEventEnvelope, RedactionBudget, AcpEventEnvelope?>? redact = null) {
        _source   = source;
        _lossless = lossless;
        _journal  = journal;
        _logger   = logger;
        _time     = time;
        _redact   = redact ?? AcpEnvelopeRedaction.TryRedact;
        _droppedUpstream = droppedUpstream ?? (() => 0);
        _liveReplies     = liveReplies;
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

    /// <summary>Ends every hold: an envelope still unredacted after its current attempt is withheld. Call it once the
    /// runtime has completed its channel, before the forwarder's final drain, so a hold does not outlast it.</summary>
    public void StopHolding() => _stopHolding.TrySetResult();

    /// <summary>Nothing will ever read <see cref="Envelopes"/>: the stage goes on redacting and recording, and hands
    /// nothing on, so a lossless stage does not stop recording once its output is full.</summary>
    public void NoForwarder() {
        _unforwarded = true;
        _forwarderGone.TrySetResult();
    }

    /// <summary>Records an envelope the runtime never sees, already safe to keep as it is, behind every envelope the
    /// runtime wrote before the call. It is not forwarded.</summary>
    public void RecordLocal(AcpEventEnvelope envelope) {
        lock (_journalGate) {
            _local.Enqueue((_read + _source.Count, envelope));
            RecordLocalUpTo(_closed ? long.MaxValue : _handled);
        }
    }

    /// <summary>
    /// Stops holding, stops waiting for the forwarder, and waits up to <paramref name="grace"/> for the stage to hand
    /// on what the runtime's channel still holds. Call it after the forwarder has stopped and before the journal is
    /// completed: what the stage has not recorded by then is noted in the journal as a gap, and never recorded.
    /// </summary>
    public async Task<bool> DrainAsync(TimeSpan grace) {
        _stopHolding.TrySetResult();
        _forwarderGone.TrySetResult();

        // Wall-clock, as the journal's own grace: a test clock advancing is not the stage making progress.
        if (await Completion.FinishedWithinAsync(grace, TimeProvider.System).ConfigureAwait(false)) return true;

        // An attempt in flight cannot be interrupted, and the journal closes next. The source's count includes any
        // ephemerals it holds, so the note can overstate the gap but never hide one.
        lock (_journalGate) {
            _abandoned = true;
            _closed    = true;
            NoteDroppedUpstream();
            _journal?.NoteUnrecorded(_unrecorded + _source.Count);
            RecordLocalUpTo(long.MaxValue);
        }

        _logger.LogWarning("Transcript redaction did not finish within {Grace}; what it still held is a gap in the journal", grace);
        return false;
    }

    async Task PumpAsync() {
        try {
            var available = new List<AcpEventEnvelope>();

            while (await _source.WaitToReadAsync().ConfigureAwait(false)) {
                available.Clear();
                long first;

                // Under the gate, so an abandonment counts each envelope either in the source or in the batch, and a
                // local envelope's place counts each one either as read or as still in the source.
                lock (_journalGate) {
                    if (_abandoned) return;
                    while (_source.TryRead(out var raw)) available.Add(raw);
                    first  = _read;
                    _read += available.Count;
                    NoteDroppedUpstream();
                    _unrecorded = available.Count(e => !e.Ephemeral);
                }

                // The forwarder would drop these unsent and the journal keeps no ephemeral, so none is worth redacting.
                var superseded = AcpTranscriptForwarder.SupersededEphemerals(available);

                for (var i = 0; i < available.Count; i++) {
                    var raw      = _liveReplies is null ? available[i] : LiveReplies.WithoutUnfinishedSecret(available[i]);
                    var redacted = superseded[i] || raw is { Ephemeral: true, Text: "" } || (raw.Ephemeral && AcpTranscriptForwarder.EstimateBytes(raw) > AcpTranscriptForwarder.DefaultMaxBatchBytes)
                        ? null
                        : await RedactAsync(raw).ConfigureAwait(false);

                    lock (_journalGate) {
                        if (_abandoned) return;

                        if (redacted is { } recorded) {
                            _journal?.Record(recorded);
                            if (!recorded.Ephemeral) _unrecorded--;
                        }

                        _handled = first + i + 1;
                        RecordLocalUpTo(_handled);
                    }

                    if (redacted is not { } envelope) continue;
                    _liveReplies?.Observe(envelope);
                    await DeliverAsync(envelope).ConfigureAwait(false);
                }
            }

            lock (_journalGate) {
                if (!_abandoned) NoteDroppedUpstream();
            }
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Transcript redaction stopped; envelopes after this point are neither recorded nor forwarded");
        } finally {
            lock (_journalGate) {
                _closed = true;
                RecordLocalUpTo(long.MaxValue);
            }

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

            if (_stopHolding.Task.IsCompleted) {
                _logger.LogWarning("Held {Kind} envelope still unredacted at shutdown after {Attempts} attempts; its text is withheld", raw.Kind, attempt);
                return AcpEnvelopeRedaction.Withheld(raw);
            }

            var delay = DelayAfter(attempt);
            _logger.LogInformation("Holding a {Kind} envelope: redaction ran out of time on attempt {Attempt}; next in {Delay}", raw.Kind, attempt, delay);

            // Stopping the hold cuts the wait short, and the next attempt is the last.
            try {
                await _stopHolding.Task.WaitAsync(delay, _time).ConfigureAwait(false);
            } catch (TimeoutException) { }
        }
    }

    async ValueTask DeliverAsync(AcpEventEnvelope envelope) {
        if (_unforwarded) return;

        if (!_lossless || envelope.Ephemeral) {
            _output.Writer.TryWrite(envelope);
            return;
        }

        // Once the forwarder is gone nothing reads any more, so a full channel drops rather than waits.
        while (!_output.Writer.TryWrite(envelope)) {
            var room = _output.Writer.WaitToWriteAsync().AsTask();
            if (await Task.WhenAny(room, _forwarderGone.Task).ConfigureAwait(false) != room || !await room.ConfigureAwait(false)) return;
        }
    }

    // Under the gate.
    void RecordLocalUpTo(long handled) {
        while (_local.TryPeek(out var next) && next.After <= handled) {
            _local.Dequeue();
            _journal?.Record(next.Envelope);
        }
    }

    void NoteDroppedUpstream() {
        var dropped = _droppedUpstream();
        _journal?.NoteUnrecorded(dropped - _notedUpstream);
        _notedUpstream = dropped;
    }

    void WarnDropped(int capacity) {
        if (_warnedDrop) return;
        _warnedDrop = true;
        _logger.LogWarning("Transcript channel full (capacity={Capacity}): the oldest undelivered envelope gives way; the forwarder is likely stalled", capacity);
    }

    // Shorter than the recorder's: a live agent's channel fills behind a hold, where a file waits for free.
    internal static TimeSpan DelayAfter(int attempt) => HeldLineRedaction.Doubling(attempt, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
}
