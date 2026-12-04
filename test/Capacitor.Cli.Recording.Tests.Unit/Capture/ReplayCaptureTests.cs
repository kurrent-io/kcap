using Capacitor.Cli.Core.Transcripts;
using Capacitor.Cli.Recording.Capture;

namespace Capacitor.Cli.Recording.Tests.Unit.Capture;

public class ReplayCaptureTests {
    const string Redacted = """{"text":"[redacted]"}""";

    static RedactionOutcome Outcome(RedactionLossReason? loss) => new(Redacted, loss, 2, 2);

    /// <summary>A kept line is the text the redaction made of it, not the raw line.</summary>
    [Test]
    [Arguments(null, LineCapture.Kept)]
    [Arguments(RedactionLossReason.OutputLimit, LineCapture.Lost)]
    [Arguments(RedactionLossReason.MalformedInput, LineCapture.Lost)]
    [Arguments(RedactionLossReason.RegexTimeout, LineCapture.Undecided)]
    [Arguments(RedactionLossReason.RecordBudget, LineCapture.Undecided)]
    public async Task A_line_is_what_the_producers_redaction_made_of_it(RedactionLossReason? loss, LineCapture capture) {
        using var replay = new CancellationTokenSource();
        var expected = new CapturedLine(capture, capture == LineCapture.Kept ? Redacted : null);

        await Assert.That(ReplayCapture.With(_ => Outcome(loss))("{}", replay.Token)).IsEqualTo(expected);
        await Assert.That(ReplayCapture.With(_ => Outcome(loss))("{}", CancellationToken.None)).IsEqualTo(expected);
    }

    const string Secret = """{"password":"hunter2hunter2"}""";

    /// <summary>A holding producer sent a line its first try ran out of time on once a retry redacted it, so a replay
    /// retries that line too.</summary>
    [Test]
    [Arguments(RedactionLossReason.RegexTimeout)]
    [Arguments(RedactionLossReason.RecordBudget)]
    public async Task A_line_whose_first_try_ran_out_of_time_is_captured_by_a_retry(RedactionLossReason loss) {
        var retried = SecretRedactor.RedactLineWithOutcome(Secret).Line;

        await Assert.That(retried).IsNotEqualTo(Secret);
        await Assert.That(ReplayCapture.AsHeld(_ => Outcome(loss), TimeProvider.System)(Secret, CancellationToken.None))
            .IsEqualTo(CapturedLine.Kept(retried));
    }

    /// <summary>A retry would redact the line for real, so the first try's own capture shows that none ran.</summary>
    [Test]
    [Arguments(null, LineCapture.Kept)]
    [Arguments(RedactionLossReason.OutputLimit, LineCapture.Lost)]
    public async Task A_line_its_first_try_settled_is_not_retried(RedactionLossReason? loss, LineCapture capture) {
        var expected = new CapturedLine(capture, capture == LineCapture.Kept ? Redacted : null);

        await Assert.That(ReplayCapture.AsHeld(_ => Outcome(loss), TimeProvider.System)(Secret, CancellationToken.None)).IsEqualTo(expected);
    }

    /// <summary>A long redaction beats while the replay waits for it, so its host does not take the recorder for a wedged
    /// one. The redaction finishes only once a beat came.</summary>
    [Test]
    public async Task A_redaction_that_runs_long_beats_while_the_replay_waits_for_it() {
        using var beaten = new ManualResetEventSlim();
        using var replay = new CancellationTokenSource();
        var decide = ReplayCapture.With(_ => {
            beaten.Wait(TimeSpan.FromSeconds(30));
            return Outcome(null);
        }, beaten.Set, TimeSpan.FromMilliseconds(10));

        await Assert.That(decide("{}", replay.Token)).IsEqualTo(CapturedLine.Kept(Redacted));
        await Assert.That(beaten.IsSet).IsTrue();
    }

    /// <summary>The replay's own time ends the wait for a long redaction, which is left to finish by itself.</summary>
    [Test]
    public async Task A_redaction_still_running_when_the_replay_runs_out_of_time_leaves_the_line_undecided() {
        var       started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var       release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var replay  = new CancellationTokenSource();
        var decide = ReplayCapture.With(_ => {
            started.TrySetResult();
            release.Task.Wait();

            return Outcome(null);
        });

        try {
            var deciding = Task.Run(() => decide("{}", replay.Token));
            await started.Task.WithinDeadlineAsync("the redaction to start");
            await replay.CancelAsync();

            await Assert.That(await deciding.WithinDeadlineAsync("the decision")).IsEqualTo(CapturedLine.Undecided);
        } finally {
            release.TrySetResult();
        }
    }

    /// <summary>The redaction ran out of its own budget during the replay: nothing is held or retried, and the source goes
    /// raw.</summary>
    [Test]
    public async Task A_replay_whose_redaction_runs_out_of_its_budget_is_incomplete() {
        using var tmp = new TempDir();
        var large = $$$"""{"type":"user","uuid":"40000000-0000-4000-8000-000000000001","message":{"role":"user","content":"{{{new string('x', CaptureRule.MaxRecordBytes / CaptureRule.MaxRewriteGrowth)}}}"}}""";
        var path  = tmp.CreateFile("t.jsonl", $"{large}\n{{\"type\":\"user\"}}\n");
        var route = CanonicalRoute.For("claude", "s", null, true, ReplayCapture.With(line =>
            SecretRedactor.RedactLineWithOutcome(line, new RedactionBudget(TimeProvider.System, TimeSpan.Zero), SecretRedactor.WatcherPatterns)))!;

        await Assert.That(await route.ReplayAsync(path, 2, CancellationToken.None)).IsFalse();
        await Assert.That(route.Active).IsTrue();
    }
}
