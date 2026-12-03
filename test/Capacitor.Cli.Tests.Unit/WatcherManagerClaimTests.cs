using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Recording;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Tests.Unit;

/// <summary>What a hook does for each holder of a source: a watcher, a daemon with a fresh or stale claim on a terminal
/// or hosted session, or nobody. With no daemon claim a hook acts as it always has, so those tests also pin that the
/// daemon is never asked.</summary>
public class WatcherManagerClaimTests : IDisposable {
    const string Key = "session-1";
    const string Line = """{"type":"user","message":{"content":"Summarise the README"}}""";

    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    readonly WireMockServer _server = WireMockServer.Start();
    readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 6, 12, 0, 0, TimeSpan.Zero));
    readonly FakeDaemon _daemon = new();
    readonly FakeWatcherSpawner _spawner = new();

    public void Dispose() => _server.Stop();

    WatcherPaths Paths => field ??= new(Config.CreateDir("watchers"));

    RecorderClaims Claims => field ??= new(Paths.Directory, _time);

    WatcherManager Watchers => field ??= Manager(Resolutions.At(_server.Url!, Config.Root));

    WatcherManager FromAgent => field ??= Manager(Resolutions.At(_server.Url!, Config.Root), new HostedAgent("agent-1", false, DaemonBridge.None));

    WatcherManager Manager(ProfileContext profiles, HostedAgent? hosted = null, ICapacitorHttpClient? http = null) => new(
        Config.Root, profiles, http ?? new FixedCapacitorHttpClient(), SystemProcessStarter.Instance, Paths, _spawner, _time, _daemon, hosted ?? HostedAgent.Terminal) {
        DrainCommits = new CommitObservation.Uncovered(),
    };

    string NewTranscript() => Config.CreateFile("t.jsonl", $"{Line}\n");

    void GoStale() => _time.Advance(RecorderClaims.Grace + TimeSpan.FromSeconds(1));

    void StubServer() {
        _server.Given(Request.Create().WithPath($"/api/sessions/{Key}/last-line").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody("""{"last_line_number": -1}"""));

        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200));
    }

    int Posts => _server.FindLogEntries(Request.Create().WithPath("/hooks/transcript").UsingPost()).Count;

    /// <summary>A real process behind a pid file, so a signal would show in whether it is still alive.</summary>
    async Task<DummyProcess> ProcessBehindPidFile() {
        var process = DummyProcess.StartSleep(30);
        await File.WriteAllTextAsync(Paths.PidFile(Key), $"{process.Pid}\n{PidIdentity.Capture(process.Pid)}");

        return process;
    }

    /// <summary>What a crashed watcher leaves: its pid file, naming a process that has gone, and its markers.</summary>
    async Task LeaveDeadWatcher() {
        using var watcher = DummyProcess.StartSleep(30);
        var identity = PidIdentity.Capture(watcher.Pid);
        watcher.Kill();
        watcher.WaitForExit();

        await File.WriteAllTextAsync(Paths.PidFile(Key), $"{watcher.Pid}\n{identity}");
        WatcherHeartbeat.Touch(Paths.HeartbeatFile(Key), _time.GetUtcNow());
        WatcherHeartbeat.Touch(Paths.StartedFile(Key), _time.GetUtcNow());
    }

    [Test]
    public async Task Watcher_held_source_stops_and_drains_as_today() {
        StubServer();
        using var watcher = await ProcessBehindPidFile();

        await Assert.That(await Watchers.KillWatcher(Key, TextWriter.Null)).IsTrue();
        await Assert.That(watcher.WaitForExit(TimeSpan.FromSeconds(5))).IsTrue();
        await Assert.That(File.Exists(Paths.PidFile(Key))).IsFalse();

        await Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(Posts).IsEqualTo(1);
        await Assert.That(_daemon.Asked).IsEmpty();
    }

    /// <summary>Neither answer lets a hook drain: an unstamped drain that wins would make the server discard the
    /// daemon's stamped copy.</summary>
    [Test]
    [Arguments(RecordingFinish.Finished)]
    [Arguments(RecordingFinish.NotHeld)]
    [Arguments(RecordingFinish.Unanswered)]
    public async Task A_fresh_daemon_claim_signals_nothing_and_asks_the_daemon_to_finish(RecordingFinish answer) {
        StubServer();
        _daemon.Answer = answer;
        Claims.TryTake(Key, "daemon", isHosted: false);
        using var process = await ProcessBehindPidFile();
        var identity = PidIdentity.Capture(process.Pid);

        await Assert.That(await Watchers.KillWatcher(Key, TextWriter.Null)).IsFalse();
        await Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(PidIdentity.IsGone(process.Pid, identity)).IsFalse();
        await Assert.That(_daemon.Asked).IsEquivalentTo([Key]);
        await Assert.That(Posts).IsEqualTo(0);
        await Assert.That(_server.LogEntries).IsEmpty();
    }

    /// <summary>The claim names the daemon that holds the source, which is the one to finish it, whatever this hook's
    /// own profile or environment would name.</summary>
    [Test]
    public async Task A_finish_goes_to_the_daemon_the_claim_names() {
        StubServer();
        Claims.TryTake(Key, "daemon-b", isHosted: false);

        await Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(_daemon.Holders.Single()).IsEqualTo("daemon-b");
    }

    /// <summary>The hook marks the end it posted, so the daemon finds it posted and takes nothing over.</summary>
    [Test]
    public async Task A_posted_end_is_marked_so_nobody_takes_it_over() {
        Claims.TryTake(Key, "daemon-b", isHosted: false);
        await Assert.That(Watchers.ClaimSessionEnd(Key, Claude)).IsEqualTo(SessionEndTurn.Yours);

        Watchers.SessionEndPosted(Key, Claude);
        _time.Advance(SessionEndRecord.TakeOver * 2);

        await Assert.That(SessionEndRecord.TryClaim(Paths, Key, Claude, _time.GetUtcNow())).IsEqualTo(SessionEndTurn.Done);
    }

    /// <summary>A daemon holding the session as a terminal one posts the end itself if its process exits with no hook in
    /// time, so the hook and the daemon race for one record, and the second to try posts nothing.</summary>
    [Test]
    public async Task A_session_end_beside_a_terminal_daemon_claim_is_claimed_once() {
        Claims.TryTake(Key, "daemon-b", isHosted: false);

        await Assert.That(Watchers.ClaimSessionEnd(Key, Claude)).IsEqualTo(SessionEndTurn.Yours);
        await Assert.That(Watchers.ClaimSessionEnd(Key, Claude)).IsEqualTo(SessionEndTurn.Pending);
        await Assert.That(Watchers.ClaimSessionEnd(Key, Claude with { Pid = 4343 })).IsEqualTo(SessionEndTurn.Yours);
    }

    /// <summary>A daemon posts no end for a hosted session, and nothing would read a record for one no daemon holds.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_session_end_with_no_terminal_daemon_claim_leaves_no_record(bool hosted) {
        if (hosted) Claims.TryTake(Key, "daemon-b", isHosted: true);

        await Assert.That(Watchers.ClaimSessionEnd(Key, Claude)).IsEqualTo(SessionEndTurn.Yours);
        await Assert.That(SessionEndRecord.Exists(Paths, Key, Claude)).IsFalse();
    }

    /// <summary>The daemon lets its claim go once it has posted, and the record it left is what holds a later hook back.</summary>
    [Test]
    public async Task A_session_end_the_daemon_already_posted_is_held_back_with_its_claim_gone() {
        SessionEndRecord.TryClaim(Paths, Key, Claude, _time.GetUtcNow());
        SessionEndRecord.MarkPosted(Paths, Key, Claude, _time.GetUtcNow());

        await Assert.That(Watchers.ClaimSessionEnd(Key, Claude)).IsEqualTo(SessionEndTurn.Done);
    }

    /// <summary>A run the session went on from owes no end, and the hook says that rather than that someone posted one.</summary>
    [Test]
    public async Task A_session_end_for_a_run_the_session_went_on_from_is_done() {
        Claims.TryTake(Key, "daemon-b", isHosted: false);
        SessionEndRecord.Settle(Paths, Key, Claude, _time.GetUtcNow());

        await Assert.That(Watchers.ClaimSessionEnd(Key, Claude)).IsEqualTo(SessionEndTurn.Done);
    }

    [Test]
    public async Task A_hook_that_cannot_name_its_process_posts_its_end() {
        Claims.TryTake(Key, "daemon-b", isHosted: false);
        SessionEndRecord.TryClaim(Paths, Key, Claude, DateTimeOffset.UtcNow);

        await Assert.That(Watchers.ClaimSessionEnd(Key, process: null)).IsEqualTo(SessionEndTurn.Yours);
    }

    static readonly ProcessIncarnation Claude = new(4242, "mac:1:2");

    /// <summary>Cursor's session-end hook sends what is left and posts the end itself after the daemon's drain, so it asks
    /// the holder by name and names no process, which leaves that end to the hook.</summary>
    [Test]
    public async Task A_finish_ahead_of_a_hooks_own_drain_asks_the_holder_naming_no_process() {
        Claims.TryTake(Key, "daemon-b", isHosted: false);

        await Watchers.FinishWithDaemonAsync(Key, NewTranscript(), "cursor", TimeSpan.FromSeconds(1));

        await Assert.That(_daemon.Asked).IsEquivalentTo([Key]);
        await Assert.That(_daemon.Holders.Single()).IsEqualTo("daemon-b");
        await Assert.That(_daemon.Froms.Single()).IsNull();
    }

    /// <summary>A stale claim may have nothing behind it, and the hook's own drain sends the session's tail either way.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_finish_ahead_of_a_hooks_own_drain_asks_nothing_without_a_fresh_claim(bool stale) {
        if (stale) {
            Claims.TryTake(Key, "daemon-b", isHosted: false);
            GoStale();
        }

        await Watchers.FinishWithDaemonAsync(Key, NewTranscript(), "cursor", TimeSpan.FromSeconds(1));

        await Assert.That(_daemon.Asked).IsEmpty();
    }

    /// <summary>The wait is what the hook can spare, short of the shared finish budget: the end post comes after it.</summary>
    [Test]
    public async Task A_finish_ahead_of_a_hooks_own_drain_waits_no_longer_than_it_is_given() {
        Claims.TryTake(Key, "daemon-b", isHosted: false);
        _daemon.Hangs = true;

        var finish = Watchers.FinishWithDaemonAsync(Key, NewTranscript(), "cursor", TimeSpan.FromMilliseconds(400));
        _time.Advance(TimeSpan.FromMilliseconds(400));

        await finish.WithinDeadlineAsync("the hook's share of its budget to run out");
    }

    /// <summary>A daemon whose source followed a process that has exited reads a hook from another process as a resumed
    /// run's, so the hook says which it runs under.</summary>
    [Test]
    public async Task A_finish_names_the_process_the_hook_runs_under() {
        StubServer();
        Claims.TryTake(Key, "daemon-b", isHosted: false);

        await Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null, from: Claude);

        await Assert.That(_daemon.Froms.Single()).IsEqualTo(Claude);
    }

    /// <summary>A daemon that predates terminal hand-off reads the frame's whole text as the key, and only it can hold a
    /// hosted claim without holding terminal ones, so a hosted source's finish says nothing more.</summary>
    [Test]
    public async Task A_hosted_claims_finish_text_is_the_bare_key() {
        StubServer();
        Claims.TryTake(Key, "daemon-b", isHosted: true);

        await Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null, from: Claude);

        await Assert.That(RecordingIpc.FinishText(Key, _daemon.Froms.Single())).IsEqualTo(Key);
    }

    /// <summary>The daemon died inside the grace and nothing listens for it. A session ending now has no later hook to
    /// find its claim stale, so this one is the last chance at its tail: the hook takes the claim and drains.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_fresh_claim_whose_holder_is_unreachable_is_taken_and_drained(bool hosted) {
        StubServer();
        _daemon.Answer = RecordingFinish.Unreachable;
        Claims.TryTake(Key, "daemon", isHosted: hosted);

        await Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.None);
        await Assert.That(Posts).IsEqualTo(1);
    }

    /// <summary>A hosted agent's own source has the daemon's catch-up coming, and that one keeps its stamps.</summary>
    [Test]
    public async Task A_fresh_hosted_claim_whose_holder_is_unreachable_is_left_to_the_catch_up_by_its_agent() {
        StubServer();
        _daemon.Answer = RecordingFinish.Unreachable;
        Claims.TryTake(Key, "daemon", isHosted: true);

        await FromAgent.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.DaemonFresh);
        await Assert.That(Posts).IsEqualTo(0);
    }

    /// <summary>Only nothing listening says the holder has gone. A daemon restarting may not hold the source yet, and one
    /// that doesn't answer may be draining it.</summary>
    [Test]
    [Arguments(RecordingFinish.NotHeld)]
    [Arguments(RecordingFinish.Unanswered)]
    public async Task A_holder_that_is_up_keeps_its_fresh_claim(RecordingFinish answer) {
        StubServer();
        _daemon.Answer = answer;
        Claims.TryTake(Key, "daemon", isHosted: false);

        await Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.DaemonFresh);
        await Assert.That(Posts).IsEqualTo(0);
    }

    /// <summary>A teardown asks for each of its sources in turn. A daemon that answers none spends the hook's budget once,
    /// and every later source is still asked, briefly, rather than each costing the whole budget again.</summary>
    [Test]
    public async Task Finishes_share_one_budget_across_a_teardown() {
        StubServer();
        _daemon.Hangs = true;
        string[] children = ["a1", "a2", "a3"];
        foreach (var child in children) Claims.TryTake($"{Key}-{child}", "daemon", isHosted: false);

        // Each ask reaches the daemon before the drain first yields, so the clock moves only once it is waiting.
        var first = Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: "a1");
        _time.Advance(WatcherManager.FinishSourceBudget);
        await first.WithinDeadlineAsync("the first finish to give up");

        foreach (var child in children.Skip(1)) {
            var next = Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: child);
            _time.Advance(WatcherManager.FinishAskFloor);
            await next.WithinDeadlineAsync($"the finish of {child} to give up at the floor");
        }

        await Assert.That(_daemon.Asked).IsEquivalentTo(children.Select(child => $"{Key}-{child}"));
        await Assert.That(Posts).IsEqualTo(0);
    }

    /// <summary>A subagent's source is its own: finishing it leaves its parent's alone.</summary>
    [Test]
    public async Task A_fresh_claim_on_a_subagent_finishes_only_that_source() {
        StubServer();
        Claims.TryTake("session-1-agent-1", "daemon", isHosted: false);

        await Watchers.InlineDrainAsync("session-1", NewTranscript(), agentId: "agent-1");

        await Assert.That(_daemon.Asked).IsEquivalentTo(["session-1-agent-1"]);
        await Assert.That(Posts).IsEqualTo(0);
    }

    /// <summary>The daemon still finishes: the hook only asked. What runs out is the hook's own wait, and a client
    /// that ignores its token can't take that from it.</summary>
    [Test]
    public async Task A_daemon_that_outlasts_the_budget_lets_the_hook_go_without_a_drain() {
        StubServer();
        Claims.TryTake(Key, "daemon", isHosted: false);
        _daemon.Hangs = true;

        var drain = Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        _time.Advance(TimeSpan.FromSeconds(5));
        await drain.WithinDeadlineAsync("the hook's budget to run out");

        await Assert.That(_daemon.Asked).IsEquivalentTo([Key]);
        await Assert.That(Posts).IsEqualTo(0);
        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.DaemonFresh);
    }

    [Test]
    public async Task A_daemon_client_that_throws_does_not_fail_the_hook() {
        StubServer();
        Claims.TryTake(Key, "daemon", isHosted: false);
        _daemon.Throws = true;

        await Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(_daemon.Asked).IsEquivalentTo([Key]);
        await Assert.That(Posts).IsEqualTo(0);
    }

    [Test]
    public async Task A_stale_claim_on_a_terminal_session_is_taken_and_drained() {
        StubServer();
        Claims.TryTake(Key, "daemon", isHosted: false);
        GoStale();
        using var process = await ProcessBehindPidFile();
        var identity = PidIdentity.Capture(process.Pid);

        await Assert.That(await Watchers.KillWatcher(Key, TextWriter.Null)).IsFalse();
        await Assert.That(PidIdentity.IsGone(process.Pid, identity)).IsFalse();
        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.DaemonStale);

        await Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.None);
        await Assert.That(Posts).IsEqualTo(1);
        await Assert.That(_daemon.Asked).IsEmpty();
    }

    /// <summary>A hook that can't post can't drain, so the claim stays for the daemon rather than end up with nobody.</summary>
    [Test]
    public async Task A_hook_with_no_server_to_post_to_leaves_a_stale_claim_alone() {
        StubServer();
        Claims.TryTake(Key, "daemon", isHosted: false);
        GoStale();

        await Manager(Resolutions.None(Config.Root)).InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.DaemonStale);
        await Assert.That(Posts).IsEqualTo(0);
    }

    /// <summary>The clock is the seam: the first read has already taken its stat when it asks the time, so the beat
    /// lands between that read and the take with nothing left to chance. The daemon woke, so the source is its again.</summary>
    [Test]
    public async Task A_beat_that_lands_before_the_take_asks_the_daemon() {
        StubServer();
        var clock  = new WakingClock(_time.GetUtcNow());
        var claims = new RecorderClaims(Paths.Directory, clock);
        claims.TryTake(Key, "daemon", isHosted: false);
        clock.Advance(RecorderClaims.Grace + TimeSpan.FromSeconds(1));
        var watchers = new WatcherManager(
            Config.Root, Resolutions.At(_server.Url!, Config.Root), new FixedCapacitorHttpClient(), SystemProcessStarter.Instance, Paths, _spawner, clock, _daemon) {
            DrainCommits = new CommitObservation.Uncovered()
        };
        clock.OnNextLook = () => claims.Beat(Key);

        await watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(_daemon.Asked).IsEquivalentTo([Key]);
        await Assert.That(Posts).IsEqualTo(0);
        await Assert.That(claims.Read(Key)).IsEqualTo(RecorderClaimState.DaemonFresh);
    }

    /// <summary>Another hook holding the spawn lock is already taking this claim, or spawning over it.</summary>
    [Test]
    public async Task A_hook_that_loses_the_spawn_lock_leaves_the_drain_to_the_winner() {
        StubServer();
        Claims.TryTake(Key, "daemon", isHosted: false);
        GoStale();

        await using (new FileStream(Paths.SpawnLockFile(Key), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            await Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.DaemonStale);
        await Assert.That(Posts).IsEqualTo(0);
    }

    /// <summary>The agent is still the daemon's, so the catch-up finishes this source with its stamps on.</summary>
    [Test]
    public async Task A_stale_hosted_claim_holds_back_a_hook_from_a_hosted_agent() {
        StubServer();
        Claims.TryTake(Key, "daemon", isHosted: true);
        GoStale();
        var claim    = Claims.ClaimFile(Key);
        var content  = await File.ReadAllTextAsync(claim);
        var lastBeat = File.GetLastWriteTimeUtc(claim);

        await Assert.That(await FromAgent.KillWatcher(Key, TextWriter.Null)).IsFalse();
        await FromAgent.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(_server.LogEntries).IsEmpty();
        await Assert.That(_daemon.Asked).IsEmpty();
        await Assert.That(await File.ReadAllTextAsync(claim)).IsEqualTo(content);
        await Assert.That(File.GetLastWriteTimeUtc(claim)).IsEqualTo(lastBeat);
    }

    /// <summary>The session was resumed by hand while its daemon is down, and nothing else would ever record it.</summary>
    [Test]
    public async Task A_stale_hosted_claim_is_taken_and_drained_by_a_hook_from_outside_an_agent() {
        StubServer();
        Claims.TryTake(Key, "daemon", isHosted: true);
        GoStale();

        await Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.None);
        await Assert.That(Posts).IsEqualTo(1);
    }

    /// <summary>Unreadable is not hosted, even to a hosted hook: nothing says a catch-up is coming, and a watcher costs
    /// stamps where waiting would cost the transcript.</summary>
    [Test]
    public async Task A_corrupt_stale_claim_is_taken_by_a_hook_from_a_hosted_agent() {
        StubServer();
        Claims.TryTake(Key, "daemon", isHosted: true);
        await File.WriteAllTextAsync(Claims.ClaimFile(Key), "garbage");
        File.SetLastWriteTimeUtc(Claims.ClaimFile(Key), _time.GetUtcNow().UtcDateTime);
        GoStale();

        await FromAgent.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.None);
        await Assert.That(Posts).IsEqualTo(1);
    }

    [Test]
    public async Task An_unclaimed_source_drains_as_today() {
        StubServer();

        await Assert.That(await Watchers.KillWatcher(Key, TextWriter.Null)).IsFalse();
        await Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(Posts).IsEqualTo(1);
        await Assert.That(_daemon.Asked).IsEmpty();
    }

    /// <summary>The worst case: a pid file naming the daemon's own pid, under a key the daemon holds. A claim says who
    /// records the source, and <c>KillWatcher</c> reads nothing else first, so the process can't be reached.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_claim_never_touches_the_pid_file(bool stale) {
        using var daemon = DummyProcess.StartSleep(30);
        var identity = PidIdentity.Capture(daemon.Pid);

        Claims.TryTake(Key, "daemon", isHosted: false);
        Claims.Beat(Key);
        await Assert.That(File.Exists(Paths.PidFile(Key))).IsFalse();

        var pidFile = $"{daemon.Pid}\n{identity}";
        await File.WriteAllTextAsync(Paths.PidFile(Key), pidFile);
        if (stale) GoStale();

        await Assert.That(await Watchers.KillWatcher(Key, TextWriter.Null)).IsFalse();
        await Assert.That(await Watchers.TryStopWatcher(Key, TextWriter.Null)).IsFalse();

        await Assert.That(PidIdentity.IsGone(daemon.Pid, identity)).IsFalse();
        await Assert.That(await File.ReadAllTextAsync(Paths.PidFile(Key))).IsEqualTo(pidFile);
    }

    /// <summary>A crashed watcher followed by a resume under the daemon. Nothing is left to signal, and the pid file
    /// would otherwise read as a watcher that could not be stopped.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_dead_watcher_beside_a_claim_is_swept(bool stale) {
        Claims.TryTake(Key, "daemon", isHosted: false);
        await LeaveDeadWatcher();
        if (stale) GoStale();
        var claim = Claims.Read(Key);

        await Assert.That(await Watchers.KillWatcher(Key, TextWriter.Null)).IsFalse();

        await Assert.That(File.Exists(Paths.PidFile(Key))).IsFalse();
        await Assert.That(File.Exists(Paths.HeartbeatFile(Key))).IsFalse();
        await Assert.That(File.Exists(Paths.StartedFile(Key))).IsFalse();
        await Assert.That(Claims.Read(Key)).IsEqualTo(claim);
    }

    [Test]
    public async Task A_pid_file_that_names_nothing_is_swept_beside_a_claim() {
        Claims.TryTake(Key, "daemon", isHosted: false);
        await File.WriteAllTextAsync(Paths.PidFile(Key), "not a pid");

        await Watchers.KillWatcher(Key, TextWriter.Null);

        await Assert.That(File.Exists(Paths.PidFile(Key))).IsFalse();
    }

    /// <summary>The pid is alive but its start token says it is another process, so the watcher it named is the dead
    /// one. The sweep takes the file and leaves the process alone.</summary>
    [Test]
    public async Task A_recycled_pid_beside_a_claim_is_swept_without_a_signal() {
        Claims.TryTake(Key, "daemon", isHosted: false);
        using var original         = DummyProcess.StartSleep(30);
        var       originalIdentity = PidIdentity.Capture(original.Pid);
        // Linux reads a start time in clock ticks, so a process started within the same tick carries the same token.
        await Task.Delay(TimeSpan.FromMilliseconds(50));
        using var recycled         = DummyProcess.StartSleep(30);
        var       recycledIdentity = PidIdentity.Capture(recycled.Pid);
        await Assert.That(recycledIdentity).IsNotEqualTo(originalIdentity);
        await File.WriteAllTextAsync(Paths.PidFile(Key), $"{recycled.Pid}\n{originalIdentity}");

        await Assert.That(await Watchers.KillWatcher(Key, TextWriter.Null)).IsFalse();

        await Assert.That(File.Exists(Paths.PidFile(Key))).IsFalse();
        await Assert.That(PidIdentity.IsGone(recycled.Pid, recycledIdentity)).IsFalse();
    }

    /// <summary>A hook holding the spawn lock may have taken the claim and be about to write this pid file.</summary>
    [Test]
    public async Task A_spawn_in_flight_keeps_its_pid_file_from_the_sweep() {
        Claims.TryTake(Key, "daemon", isHosted: false);
        await LeaveDeadWatcher();

        await using (new FileStream(Paths.SpawnLockFile(Key), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            await Watchers.KillWatcher(Key, TextWriter.Null);

        await Assert.That(File.Exists(Paths.PidFile(Key))).IsTrue();
    }

    /// <summary>Another process can hold these while cleanup runs. Unlinking a held one hands the next taker a fresh
    /// inode that conflicts with nothing, and both go on to start a recorder.</summary>
    [Test]
    public async Task Cleanup_leaves_a_spawn_lock_someone_holds() {
        await using (new FileStream(Paths.SpawnLockFile(Key), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None)) {
            await Assert.That(Watchers.PurgeAuxiliaryFiles()).IsEqualTo(0);
            await Assert.That(File.Exists(Paths.SpawnLockFile(Key))).IsTrue();
        }

        await Assert.That(Watchers.PurgeAuxiliaryFiles()).IsEqualTo(1);
        await Assert.That(File.Exists(Paths.SpawnLockFile(Key))).IsFalse();
    }

    /// <summary>Cleanup's exit code is part of stopping the outgoing recorders, so a dead pid file must not fail it.</summary>
    [Test]
    public async Task Cleanup_sweeps_a_dead_watcher_beside_a_claim_and_keeps_the_claim() {
        Claims.TryTake(Key, "daemon", isHosted: false);
        await LeaveDeadWatcher();
        await File.WriteAllTextAsync(Paths.SpawnLockFile(Key), "");

        var exit = await new CleanupCommand(Watchers, new StandardStreams(TextWriter.Null, TextWriter.Null, TextReader.Null)).HandleCleanup();

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(Directory.GetFiles(Paths.Directory)).IsEquivalentTo([Claims.ClaimFile(Key)]);
        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.DaemonFresh);
    }

    [Test]
    public async Task EnsureWatcherRunning_spawns_nothing_for_a_fresh_claim() {
        Claims.TryTake(Key, "daemon", isHosted: false);

        await Watchers.EnsureWatcherRunning(Key, NewTranscript(), agentId: "child");

        await Assert.That(_spawner.Spawned).IsEmpty();
        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.DaemonFresh);
    }

    /// <summary>A hosted session on a watcher would go unstamped for the rest of its life, and the daemon's catch-up
    /// resumes it anyway.</summary>
    [Test]
    public async Task EnsureWatcherRunning_spawns_nothing_for_a_stale_hosted_claim_from_a_hosted_agent() {
        Claims.TryTake(Key, "daemon", isHosted: true);
        GoStale();

        await FromAgent.EnsureWatcherRunning(Key, NewTranscript(), agentId: "child");

        await Assert.That(_spawner.Spawned).IsEmpty();
        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.DaemonStale);
    }

    /// <summary>No catch-up is coming for a session its daemon doesn't know is running.</summary>
    [Test]
    public async Task EnsureWatcherRunning_from_outside_an_agent_takes_a_stale_hosted_claim_and_spawns() {
        Claims.TryTake(Key, "daemon", isHosted: true);
        GoStale();

        await Watchers.EnsureWatcherRunning(Key, NewTranscript(), agentId: "child");

        await Assert.That(_spawner.Spawned).IsNotEmpty();
        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.None);
    }

    /// <summary>A watcher can't start with no server to reach, so taking the claim here would stop a daemon that was
    /// only asleep and leave the source with no recorder.</summary>
    [Test]
    public async Task EnsureWatcherRunning_with_no_server_to_post_to_leaves_a_stale_claim_alone() {
        Claims.TryTake(Key, "daemon", isHosted: false);
        GoStale();

        await Manager(Resolutions.None(Config.Root)).EnsureWatcherRunning(Key, NewTranscript(), agentId: "child");

        await Assert.That(_spawner.Spawned).IsEmpty();
        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.DaemonStale);
    }

    /// <summary>With no claim, the spawner stays the one that refuses and says why.</summary>
    [Test]
    public async Task EnsureWatcherRunning_with_no_server_and_no_claim_reaches_the_spawner_as_today() {
        await Manager(Resolutions.None(Config.Root)).EnsureWatcherRunning(Key, NewTranscript(), agentId: "child");

        await Assert.That(_spawner.Keys).IsEquivalentTo([Key]);
    }

    /// <summary>A daemon gone past the grace hands a terminal session to a watcher, and it stays there.</summary>
    [Test]
    public async Task EnsureWatcherRunning_takes_a_stale_terminal_claim_and_spawns() {
        Claims.TryTake(Key, "daemon", isHosted: false);
        GoStale();

        await Watchers.EnsureWatcherRunning(Key, NewTranscript(), agentId: "child");

        await Assert.That(_spawner.Keys).IsEquivalentTo([Key]);
        await Assert.That(Claims.Read(Key)).IsEqualTo(RecorderClaimState.None);
    }

    [Test]
    public async Task EnsureWatcherRunning_spawns_as_today_with_no_claim() {
        await Watchers.EnsureWatcherRunning(Key, NewTranscript(), agentId: "child");

        await Assert.That(_spawner.Keys).IsEquivalentTo([Key]);
    }

    /// <summary>A laptop sleeps, a hook starts a watcher on wake, and the daemon's recorder ticks after it. Nothing it
    /// holds may reach the server from then on: not the rest of the loop, and not a final drain beside the watcher.</summary>
    [Test]
    public async Task A_recorder_that_lost_its_claim_stops_sending() {
        var path      = NewTranscript();
        var source    = new RecordingSource(Key, "child", path, "claude", null);
        var transport = new FakeRecorderTransport { IsConnected = true };
        var server    = new CapacitorServer("http://127.0.0.1:1", Config.Root, Resolutions.None(Config.Root));
        var context   = new RecorderContext(server, new FakeRecorderHousekeeping(), _time, _ => { }, () => { });
        Claims.TryTake(source.Key, "daemon", isHosted: false);
        using var recorder = new TranscriptRecorder(source, transport, new NoStamps(), _time, context, Claims);

        var run = recorder.RunAsync(CancellationToken.None);
        await Ticking(() => transport.Batches.Count > 0, "the recorder's first line");

        GoStale();
        await Watchers.EnsureWatcherRunning(source.Key, path, agentId: "child");
        await Assert.That(_spawner.Keys).IsEquivalentTo([source.Key]);

        await Ticking(() => run.IsCompleted, "the recorder to stop at its next tick");
        await run;

        var sent = transport.Batches.Count;
        await File.AppendAllTextAsync(path, $"{Line}\n");
        await recorder.FinishAsync(CancellationToken.None);

        await Assert.That(recorder.LostClaim).IsTrue();
        await Assert.That(transport.Batches.Count).IsEqualTo(sent);
        await Assert.That(transport.DrainCompletes).IsEqualTo(0);
    }

    /// <summary>Moves the clock until <paramref name="condition"/> holds, so a recorder's ticks come round.</summary>
    async Task Ticking(Func<bool> condition, string what) {
        var deadline = DateTimeOffset.UtcNow + BoundedWait.Deadline;

        while (!condition()) {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException($"Never saw: {what}");

            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1);
        }
    }

    /// <summary>Runs <see cref="OnNextLook"/> the next time something asks the time, then behaves.</summary>
    sealed class WakingClock(DateTimeOffset start) : FakeTimeProvider(start) {
        public Action? OnNextLook { get; set; }

        public override DateTimeOffset GetUtcNow() {
            var look = OnNextLook;
            OnNextLook = null;
            look?.Invoke();

            return base.GetUtcNow();
        }
    }

    /// <summary>A hook past its own check when the person disabled the session, on the way to starting a recorder.</summary>
    [Test]
    public async Task A_disabled_session_gets_no_watcher() {
        DisabledSessions.Mark(Key, Config.Root);

        await Watchers.EnsureWatcherRunning(Key, NewTranscript(), agentId: null);

        await Assert.That(_spawner.Keys).IsEmpty();
    }

    [Test]
    public async Task A_disabled_sessions_subagent_gets_no_watcher() {
        DisabledSessions.Mark(Key, Config.Root);

        await Watchers.EnsureWatcherRunning($"{Key}-sub-1", NewTranscript(), "sub-1", Key);

        await Assert.That(_spawner.Keys).IsEmpty();
    }

    /// <summary>Hooks stay quiet for an exclusion by reading the marker themselves, and it goes no further than that.</summary>
    [Test]
    public async Task An_excluded_session_still_gets_a_watcher_and_a_drain() {
        StubServer();
        DisabledSessions.Exclude(Key, Config.Root);

        await Watchers.EnsureWatcherRunning(Key, NewTranscript(), agentId: null);
        await Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(_spawner.Keys).IsNotEmpty();
        await Assert.That(Posts).IsGreaterThan(0);
    }

    /// <summary>With the daemon's claim gone this reads as nobody's source, and a drain from a hook would send the whole
    /// transcript of what the person just deleted.</summary>
    [Test]
    public async Task A_disabled_session_is_not_drained_by_a_hook() {
        StubServer();
        DisabledSessions.Mark(Key, Config.Root);

        await Watchers.InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(Posts).IsEqualTo(0);
    }

    /// <summary>A disable can land while a drain past its first check waits on the server: from then on the drain sends
    /// nothing, the chunks it has yet to post included, since the daemon's claim has gone and the command deletes the
    /// session behind it.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_disable_landing_mid_drain_stops_what_is_left_of_it(bool afterFirstChunk) {
        var transcript = Config.CreateFile("t.jsonl", string.Concat(Enumerable.Repeat($"{Line}\n", TranscriptBatchBuffer.MaxLines + 1)));

        _server.Given(Request.Create().WithPath($"/api/sessions/{Key}/last-line").UsingGet())
            .RespondWith(Response.Create().WithCallback(_ => {
                if (!afterFirstChunk) DisabledSessions.Mark(Key, Config.Root);

                return Answer("""{"last_line_number": -1}""");
            }));
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost())
            .RespondWith(Response.Create().WithCallback(_ => {
                DisabledSessions.Mark(Key, Config.Root);

                return Answer("{}");
            }));

        await Watchers.InlineDrainAsync(Key, transcript, agentId: null);

        await Assert.That(Posts).IsEqualTo(afterFirstChunk ? 1 : 0);

        static WireMock.ResponseMessage Answer(string body) => new() {
            StatusCode = 200,
            BodyData   = new WireMock.Util.BodyData { DetectedBodyType = WireMock.Types.BodyType.String, BodyAsString = body },
        };
    }

    /// <summary>The client chain the container builds, against the stub server. Only the credential source stands in, and
    /// the transport under the chain when one is given.</summary>
    ServiceProvider Container(ProfileContext profiles, ICredentialSource credentials, HttpMessageHandler? transport = null) {
        var services = new ServiceCollection();
        services.AddSingleton(Config.Root);
        services.AddSingleton(profiles);
        services.AddSingleton(new CapacitorServer(_server.Url!, Config.Root, profiles));
        services.AddCapacitorHttp(ProfileOverrides.None, MachineAuth.None);
        services.AddSingleton(credentials);
        if (transport is not null) services.AddHttpClient(CapacitorClients.Default).ConfigurePrimaryHttpMessageHandler(() => transport);

        return services.BuildServiceProvider();
    }

    void StubLastLine() =>
        _server.Given(Request.Create().WithPath($"/api/sessions/{Key}/last-line").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"last_line_number": -1}"""));

    int PostsTo(string path) => _server.LogEntries.Count(e => e.RequestMessage.Path == path);

    /// <summary>A chunk whose post failed is posted again after a backoff, and a disable can land inside it: the attempt
    /// after it sends nothing.</summary>
    [Test]
    public async Task A_disable_landing_in_a_retry_backoff_stops_the_next_attempt() {
        StubServer();
        var profiles = Resolutions.At(_server.Url!, Config.Root);
        using var transport = new FirstTranscriptPostDrops();
        await using var container = Container(profiles, new NoCredential(), transport);
        using var deadline  = new CancellationTokenSource(BoundedWait.Deadline);
        var       drain     = Manager(profiles, http: container.GetRequiredService<ICapacitorHttpClient>()).InlineDrainAsync(Key, NewTranscript(), agentId: null);

        // The backoff runs on the fake clock, so the next attempt waits for this.
        while (transport.Attempts == 0 && !drain.IsCompleted) await Task.Delay(20, deadline.Token);
        DisabledSessions.Mark(Key, Config.Root);

        while (!drain.IsCompleted) {
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20, deadline.Token);
        }
        await drain;

        await Assert.That(transport.Attempts).IsEqualTo(1);
        await Assert.That(Posts).IsEqualTo(0);
    }

    /// <summary>The background client's own handler answers a 401 by rotating the bearer and sending the same content
    /// again, inside one attempt of the drain's retry loop. A disable landing during that rotation stops the resend.</summary>
    [Test]
    public async Task A_disable_landing_while_a_refused_bearer_rotates_stops_the_resend() {
        var profiles = Resolutions.At(_server.Url!, Config.Root);
        StubLastLine();
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost().WithHeader("Authorization", "Bearer refused"))
            .RespondWith(Response.Create().WithStatusCode(401));
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost().WithHeader("Authorization", "Bearer rotated"))
            .RespondWith(Response.Create().WithStatusCode(200));
        await using var container = Container(profiles, new RotatingCredentials(() => DisabledSessions.Mark(Key, Config.Root)));

        await Manager(profiles, http: container.GetRequiredService<ICapacitorHttpClient>()).InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(_server.LogEntries.Where(e => e.RequestMessage.Path == "/hooks/transcript").Select(e => e.RequestMessage.Headers!["Authorization"].Single()))
            .IsEquivalentTo(["Bearer refused"]);
    }

    /// <summary>The background client follows a 307 itself, sending the POST again to the hop within one attempt. A disable
    /// landing while the server answers the first send leaves the hop unsent.</summary>
    [Test]
    public async Task A_disable_landing_before_a_redirected_post_leaves_the_hop_unsent() {
        var profiles = Resolutions.At(_server.Url!, Config.Root);
        StubLastLine();
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost())
            .RespondWith(Response.Create().WithCallback(_ => {
                DisabledSessions.Mark(Key, Config.Root);

                var moved = new WireMock.ResponseMessage { StatusCode = 307 };
                moved.AddHeader("Location", $"{_server.Url}/hooks/transcript-moved");

                return moved;
            }));
        _server.Given(Request.Create().WithPath("/hooks/transcript-moved").UsingPost()).RespondWith(Response.Create().WithStatusCode(200));
        await using var container = Container(profiles, new NoCredential());

        await Manager(profiles, http: container.GetRequiredService<ICapacitorHttpClient>()).InlineDrainAsync(Key, NewTranscript(), agentId: null);

        await Assert.That(PostsTo("/hooks/transcript")).IsEqualTo(1);
        await Assert.That(PostsTo("/hooks/transcript-moved")).IsEqualTo(0);
    }

    /// <summary>A server that takes no sign-in.</summary>
    sealed class NoCredential : ICredentialSource {
        public Task<CredentialState> ResolveAsync(CancellationToken ct = default) => Task.FromResult(new CredentialState(null, AuthStatus.NoAuthRequired));

        public Task<CredentialState> RotateAsync(string? refused, CancellationToken ct = default) => ResolveAsync(ct);
    }

    /// <summary>A bearer the server refuses, rotated to one it takes; <paramref name="rotating"/> runs during the rotation.</summary>
    sealed class RotatingCredentials(Action rotating) : ICredentialSource {
        public Task<CredentialState> ResolveAsync(CancellationToken ct = default) => Task.FromResult(new CredentialState("refused", AuthStatus.Ok));

        public Task<CredentialState> RotateAsync(string? refused, CancellationToken ct = default) {
            rotating();

            return Task.FromResult(new CredentialState("rotated", AuthStatus.Ok));
        }
    }

    /// <summary>Drops the first transcript post at the transport, as a reset connection does, and sends the rest.</summary>
    sealed class FirstTranscriptPostDrops() : DelegatingHandler(new SocketsHttpHandler()) {
        int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            if (request.RequestUri?.AbsolutePath != "/hooks/transcript") return base.SendAsync(request, ct);

            return Interlocked.Increment(ref _attempts) == 1
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("Connection reset by peer"))
                : base.SendAsync(request, ct);
        }
    }

    sealed class FakeDaemon : IDaemonRecordingClient {
        readonly List<string> _asked = [];
        readonly List<string?> _holders = [];
        readonly List<ProcessIncarnation?> _froms = [];

        public RecordingFinish Answer { get; set; } = RecordingFinish.NotHeld;

        public bool Hangs { get; set; }

        public bool Throws { get; set; }

        public IReadOnlyList<string> Asked {
            get {
                lock (_asked) return [.._asked];
            }
        }

        public IReadOnlyList<string?> Holders {
            get {
                lock (_asked) return [.._holders];
            }
        }

        public IReadOnlyList<ProcessIncarnation?> Froms {
            get {
                lock (_asked) return [.._froms];
            }
        }

        public Task<RecordingHandOver> TryRecordAsync(RecordingSource source, bool skipTitle, int? follows, CancellationToken ct) => Task.FromResult(RecordingHandOver.Unanswered);

        public IReadOnlyList<string> Daemons() => [];

        public Task<RecordingDisableAnswer> DisableSessionAsync(string daemonName, string sessionId, CancellationToken ct) => Task.FromResult(new RecordingDisableAnswer(RecordingDisable.NoSocket));

        public async Task<RecordingFinish> FinishSourceAsync(string key, string? holder, ProcessIncarnation? from, CancellationToken ct) {
            lock (_asked) {
                _asked.Add(key);
                _holders.Add(holder);
                _froms.Add(from);
            }

            if (Throws) throw new InvalidOperationException("The daemon went away.");
            if (Hangs) await new TaskCompletionSource().Task;

            return Answer;
        }
    }
}
