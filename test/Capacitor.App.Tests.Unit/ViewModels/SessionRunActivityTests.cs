using Capacitor.App.ViewModels;
using System.Reactive.Disposables;
using Capacitor.Cli.Core;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.App.Tests.Unit.ViewModels;

public class SessionRunActivityTests {
    static readonly DateTimeOffset T0 = new(2026, 10, 8, 10, 0, 0, TimeSpan.Zero);

    static SessionRuns RunningCommand(bool seeded = false) {
        var runs = new SessionRuns(new FakeTimeProvider(T0));
        runs.Apply(new([], [], [
            new RunSignal.Started("c1", "make check", "", T0, RunKind.Shell, Provisional: true),
            new RunSignal.Detached("c1", "b1"),
        ]));
        if (seeded) runs.MarkSeeded();
        return runs;
    }

    /// The daemon forgets a subagent at every pause, so this count is all the rail has of it then.
    [Test]
    public async Task A_paused_subagent_is_published_apart_from_commands() {
        var runs = new SessionRuns(new FakeTimeProvider(T0));
        runs.Apply(new([], [], [
            new RunSignal.Started("c1", "Review the diff", "", T0),
            new RunSignal.Detached("c1", "s1"),
            new RunSignal.Waiting("c1", "s1", T0.AddMinutes(1)),
        ]));
        using var activity = new SessionRunActivity();
        IReadOnlyDictionary<string, RunningWork> latest = new Dictionary<string, RunningWork>();
        using var subscription = activity.Running.Subscribe(running => latest = running);

        using var tracked = activity.Track("local:a1", runs);

        await Assert.That(latest.GetValueOrDefault("local:a1")).IsEqualTo(new RunningWork(0, 1));
    }

    /// Reopening a session builds the incoming workspace before the outgoing one is torn down;
    /// that teardown must not erase the count the incoming one reported.
    [Test]
    public async Task An_outgoing_registration_leaves_the_incoming_count_standing() {
        using var activity = new SessionRunActivity();
        IReadOnlyDictionary<string, RunningWork> latest = new Dictionary<string, RunningWork>();
        using var subscription = activity.Running.Subscribe(running => latest = running);

        var outgoing = activity.Track("local:a1", RunningCommand());
        using (activity.Track("local:a1", RunningCommand())) {
            outgoing.Dispose();
            await Assert.That(latest.GetValueOrDefault("local:a1").Commands).IsEqualTo(1);
        }
        await Assert.That(latest.ContainsKey("local:a1")).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_closed_workspace_keeps_tracking_commands_until_the_session_ends(bool alreadyRunning) {
        Action<RunningWork>? report = null;
        Action? ended = null;
        var stopped = false;
        using var activity = new SessionRunActivity((_, changed, finished, _) => {
            report = changed;
            ended = finished;
            return Disposable.Create(() => stopped = true);
        });
        IReadOnlyDictionary<string, RunningWork> latest = new Dictionary<string, RunningWork>();
        using var subscription = activity.Running.Subscribe(running => latest = running);
        activity.Track("local:a1", alreadyRunning ? RunningCommand() : new SessionRuns(new FakeTimeProvider(T0))).Dispose();

        await Assert.That(latest.GetValueOrDefault("local:a1").Commands).IsEqualTo(alreadyRunning ? 1 : 0);
        report!(new(2, 0));
        await Assert.That(latest.GetValueOrDefault("local:a1").Commands).IsEqualTo(2);
        report(default);
        await Assert.That(latest.ContainsKey("local:a1")).IsFalse();
        await Assert.That(stopped).IsFalse();
        report(new(1, 0));
        await Assert.That(latest.GetValueOrDefault("local:a1").Commands).IsEqualTo(1);
        ended!();
        await Assert.That(latest.ContainsKey("local:a1")).IsFalse();
        await Assert.That(stopped).IsTrue();
    }

    [Test]
    public async Task Reopening_stops_the_old_monitor_and_ignores_its_late_result() {
        Action<RunningWork>? report = null;
        var stopped = false;
        using var activity = new SessionRunActivity((_, changed, _, _) => {
            report = changed;
            return Disposable.Create(() => stopped = true);
        });
        IReadOnlyDictionary<string, RunningWork> latest = new Dictionary<string, RunningWork>();
        using var subscription = activity.Running.Subscribe(running => latest = running);
        activity.Track("remote:a1", RunningCommand()).Dispose();
        using var reopened = activity.Track("remote:a1", RunningCommand(seeded: true));
        await Assert.That(stopped).IsTrue();
        report!(default);
        await Assert.That(latest.GetValueOrDefault("remote:a1").Commands).IsEqualTo(1);
    }

    /// A reopened workspace has read nothing yet; counting its empty rows would drop a waiting
    /// parent's subagents and move its rail row into Waiting on you until the first read.
    [Test]
    public async Task A_reopened_workspace_counts_only_once_it_has_read_its_transcript() {
        Action<RunningWork>? report = null;
        var stopped = false;
        using var activity = new SessionRunActivity((_, changed, _, _) => {
            report = changed;
            return Disposable.Create(() => stopped = true);
        });
        IReadOnlyDictionary<string, RunningWork> latest = new Dictionary<string, RunningWork>();
        using var subscription = activity.Running.Subscribe(running => latest = running);
        activity.Track("remote:a1", RunningCommand(seeded: true)).Dispose();
        report!(new(0, 2));

        var runs = new SessionRuns(new FakeTimeProvider(T0));
        using var reopened = activity.Track("remote:a1", runs);
        await Assert.That(latest.GetValueOrDefault("remote:a1")).IsEqualTo(new RunningWork(0, 2));
        await Assert.That(stopped).IsFalse();

        runs.MarkSeeded();
        await Assert.That(latest.ContainsKey("remote:a1")).IsFalse();
        await Assert.That(stopped).IsTrue();
    }

    [Test]
    public async Task A_workspace_closed_before_its_first_read_leaves_the_monitor_running() {
        var monitors = 0;
        var stopped = 0;
        Action<RunningWork>? report = null;
        using var activity = new SessionRunActivity((_, changed, _, _) => {
            monitors++;
            report = changed;
            return Disposable.Create(() => stopped++);
        });
        IReadOnlyDictionary<string, RunningWork> latest = new Dictionary<string, RunningWork>();
        using var subscription = activity.Running.Subscribe(running => latest = running);
        activity.Track("remote:a1", RunningCommand(seeded: true)).Dispose();
        report!(new(0, 1));

        activity.Track("remote:a1", new SessionRuns(new FakeTimeProvider(T0))).Dispose();

        await Assert.That(monitors).IsEqualTo(1);
        await Assert.That(stopped).IsEqualTo(0);
        await Assert.That(latest.GetValueOrDefault("remote:a1")).IsEqualTo(new RunningWork(0, 1));
    }

    /// Two views of one session overlap: the older one changing must not stop the newer one's monitor.
    [Test]
    public async Task An_older_view_changing_leaves_a_newer_views_monitor_running() {
        Action<RunningWork>? report = null;
        var stopped = false;
        using var activity = new SessionRunActivity((_, changed, _, _) => {
            report = changed;
            return Disposable.Create(() => stopped = true);
        });
        IReadOnlyDictionary<string, RunningWork> latest = new Dictionary<string, RunningWork>();
        using var subscription = activity.Running.Subscribe(running => latest = running);
        var older = RunningCommand(seeded: true);
        using var olderView = activity.Track("remote:a1", older);
        activity.Track("remote:a1", RunningCommand(seeded: true)).Dispose();
        report!(new(0, 3));

        older.Clear();

        await Assert.That(stopped).IsFalse();
        await Assert.That(latest.GetValueOrDefault("remote:a1")).IsEqualTo(new RunningWork(0, 3));
    }

    sealed class DisposalRecordingFeed : IChatTranscriptFeed {
        public bool Disposed { get; private set; }
        public FeedRead ReadAppended() => new(FeedStatus.Ok, []);
        public long? CurrentOffset => 0;
        public void Dispose() => Disposed = true;
    }

    /// A monitor that fails to start leaves no handed feed open and no stale count behind.
    [Test]
    public async Task A_monitor_that_fails_to_start_closes_the_handed_feed_and_drops_the_count() {
        var feed = new DisposalRecordingFeed();
        using var activity = new SessionRunActivity((_, _, _, _) => throw new InvalidOperationException("boom"));
        IReadOnlyDictionary<string, RunningWork> latest = new Dictionary<string, RunningWork>();
        using var subscription = activity.Running.Subscribe(running => latest = running);
        var runs = RunningCommand();
        var registration = activity.Track("local:a1", runs, () => new TranscriptFeedHandoff(feed, "k", runs));

        await Assert.That(registration.Dispose).Throws<InvalidOperationException>();
        await Assert.That(feed.Disposed).IsTrue();
        await Assert.That(latest.ContainsKey("local:a1")).IsFalse();
    }

    [Test]
    public async Task Synchronous_completion_disposes_the_monitor() {
        var stopped = false;
        using var activity = new SessionRunActivity((_, _, ended, _) => {
            ended();
            return Disposable.Create(() => stopped = true);
        });
        activity.Track("local:a1", RunningCommand()).Dispose();
        await Assert.That(stopped).IsTrue();
    }
}
