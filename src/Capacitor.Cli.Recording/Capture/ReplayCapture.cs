using Capacitor.Cli.Core.Transcripts;

namespace Capacitor.Cli.Recording.Capture;

/// <summary>Captures a line for a replay as its producer did, by running that producer's redaction on it: a line it
/// sends is kept, as the text it sent, and one it replaces with a capture-loss line is lost. A redaction out of its own
/// time, or the replay's, leaves the line undecided and the replay stops there: a replay never holds, retries or marks a
/// line.</summary>
public static class ReplayCapture {
    /// <param name="redact">The producer's redaction of one line, with its own patterns and budget.</param>
    /// <param name="beat">Called while a redaction runs long, so a host watching the replay's thread does not take it for
    /// a wedged one and restart it on the same line.</param>
    public static LineCaptureDecider With(Func<string, RedactionOutcome> redact, Action? beat = null) =>
        With(redact, beat, TranscriptRecorder.HeartbeatSlice);

    internal static LineCaptureDecider With(Func<string, RedactionOutcome> redact, Action? beat, TimeSpan beatEvery) =>
        (line, ct) => {
            if (!ct.CanBeCanceled && beat is null) return Of(redact(line));
            if (ct.IsCancellationRequested) return CapturedLine.Undecided;

            // Off this thread, so the replay's time ends the wait even while a long line is still being redacted.
            var redacting = Task.Run(() => redact(line), CancellationToken.None);

            try {
                while (!redacting.Wait(beatEvery, ct)) beat?.Invoke();
            } catch (OperationCanceledException) {
                // It ends within its own budget; nobody waits for it.
                _ = redacting.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

                return CapturedLine.Undecided;
            }

            return Of(redacting.Result);
        };

    /// <summary>Captures a line as a producer that holds a line until its redaction finishes sent it: by
    /// <paramref name="firstTry"/>, or, when that runs out of time, by a retry under the budget a hold's retries end at.
    /// The retry runs the same patterns, so it sends the text the first try would have.</summary>
    public static LineCaptureDecider AsHeld(Func<string, RedactionOutcome> firstTry, TimeProvider clock, Action? beat = null) =>
        With(line => {
            var first = firstTry(line);

            return first.Loss is { } loss && loss.IsTransient() ? TranscriptCapture.RedactRecorded(line, clock) : first;
        }, beat);

    static CapturedLine Of(RedactionOutcome outcome) =>
        outcome.Loss switch {
            null                                 => CapturedLine.Kept(outcome.Line),
            { } reason when reason.IsTransient() => CapturedLine.Undecided,
            _                                    => CapturedLine.Lost,
        };
}
