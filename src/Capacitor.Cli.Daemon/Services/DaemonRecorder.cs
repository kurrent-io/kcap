using Capacitor.Cli.Sqlite.History;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.Harness.Claude;
using Capacitor.Cli.Recording.History;
using Capacitor.Cli.Recording.PrDetection;
using Capacitor.Models.Transcripts.UserMessages;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// Records this daemon's hosted Claude sessions in its own process, so a hosted session needs no watcher. Off until
/// <see cref="DaemonConfig.RecordHostedClaude"/> is set and the server has said it can stop a source; while off it opens
/// no connection and takes no claim.
///
/// <para>A source's life is one claim and one list entry around one <see cref="RecorderHost"/> entry. Its claim is taken
/// under the spawn lock with the live-watcher check inside it, before the list entry and before the host hears of it,
/// because a host adding a source with no claim reads it as lost and silently records nothing. A source that finished
/// lets its claim go, and only once its key has left the host: a take behind a release while the key is still held is
/// refused by the host and leaves the claim with nothing beating it. A source that lost its claim touches it no more,
/// since it is someone else's. A shutdown lets go only of what no agent comes back for: the next boot picks up the rest.</para>
///
/// <para>A terminal session's source has no agent to end it, so its Claude process does: the source finishes once that
/// process has gone, if no hook finished it first, and the session's end is posted as a watcher's parent monitor posts
/// it, after a grace that lets a late SessionEnd hook post its own instead. The hook and this daemon race for one
/// <see cref="SessionEndRecord"/> per process, so a restart in between can't post a second end. A session its hooks show
/// running in another process, by the exit or within the grace, is followed there rather than ended. Each source ends
/// once, by whichever of its hook, its process or the server gets there first. It is beaten only while the connection is
/// up, because a terminal session costs nothing on a watcher, and a watcher may reach the server this daemon can't.</para>
///
/// <para>A session a person disabled is refused at every way in, and <see cref="DisableSessionAsync"/> ends what is
/// already running. Those two meet without a lock, because the marker is on disk before the command asks: whoever takes a
/// source publishes it and then reads the marker in <see cref="Start"/>, and the disable reads what is published after
/// the marker went down, so one of them sees the other.</para>
/// </summary>
internal sealed partial class DaemonRecorder : IAsyncDisposable {
    // A lost spawn lock is another process in the same few file operations, and a launch waits behind these.
    const int TakeAttempts = 4;
    static readonly TimeSpan TakeRetryGap = TimeSpan.FromMilliseconds(50);

    // A launch's lane waits here, and the restore can hold a key for its whole window.
    static readonly TimeSpan ClaimWait = TimeSpan.FromSeconds(1);

    // A fresh claim that isn't this daemon's goes stale within the grace if its holder is dead.
    static readonly TimeSpan RestoreRetryGap = TimeSpan.FromSeconds(1);
    static readonly TimeSpan RestoreWindow   = RecorderClaims.Grace + TimeSpan.FromSeconds(5);

    // A hub round trip the connection has already asked for. The boot's resumes wait behind it, and only with a list to
    // pick up: an answer that takes longer leaves that list for the next boot.
    internal static readonly TimeSpan AnswerWait = TimeSpan.FromSeconds(10);

    /// <summary>Beside the shutdown's report to the server and no longer than it, so it adds nothing to a shutdown. Of
    /// this, 2 seconds stay back for the spool, which is what a host keeps of any bound from 4 seconds up.</summary>
    internal static readonly TimeSpan ShutdownBound = TimeSpan.FromSeconds(5);

    /// <summary>How long <c>kcap disable</c> waits on what a session had under way. A person is waiting, and past this
    /// the command says what it couldn't confirm.</summary>
    internal static readonly TimeSpan DisableBound = TimeSpan.FromSeconds(5);

    /// <summary>How long whoever takes a source waits for the history kept ahead of the server's answer to stop. Only a
    /// store that stands still takes longer, and a launch does not wait for one.</summary>
    internal static readonly TimeSpan RecoveryStopBound = TimeSpan.FromSeconds(5);

    /// <summary>How often a terminal source's process is looked at, as a watcher's parent monitor looks at its own.</summary>
    internal static readonly TimeSpan ProcessCheck = TimeSpan.FromSeconds(5);

    /// <summary>How long after a terminal session's process exits its end waits for the SessionEnd hook, whose detached
    /// continuation can run that long after the process has gone.</summary>
    internal static readonly TimeSpan SessionEndGrace = TimeSpan.FromSeconds(15);

    readonly DaemonConfig _config;
    readonly CapacitorServer _server;
    readonly RecordingProbe _serverRecords;
    readonly Func<ISilenceableRecorderTransport> _connect;
    readonly Func<RecordedSource, Action<string>, Action, Action, IRecorderHousekeeping> _housekeeping;
    readonly TimeProvider _time;
    readonly ILogger _logger;
    readonly LocalHistory? _history;
    readonly Func<ProcessIncarnation, bool> _processExited;
    readonly Func<RecordedSource, JsonObject, Task<SessionEndDelivery>> _postSessionEnd;
    readonly WatcherPaths _paths;
    readonly RecorderClaims _claims;
    readonly WatcherLiveness _liveness;
    readonly RecordedSourceList _list;
    readonly InputLogs _inputLogs;
    readonly KeyedAsyncGate _keys = new();
    readonly ConcurrentDictionary<string, Tracked> _sources = new(StringComparer.Ordinal);
    readonly KeyedAsyncGate _agentGates = new();
    readonly ConcurrentDictionary<Task, string> _moves = new();
    readonly ConcurrentQueue<(RecordedSource Source, bool InScope, bool MayImport)> _letGo = new();
    // A log a launch opened without a claim, by source key, with the agent it was opened for, until a hook hands the
    // source over.
    readonly ConcurrentDictionary<string, string> _unclaimedLogs = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, LocalRecovery> _recoveries = new(StringComparer.Ordinal);
    readonly CancellationTokenSource _closing = new();

    // Taken up front, because its source can be disposed under a late restore.
    readonly CancellationToken _closed;
    readonly Lazy<RecorderHost> _host;

    // A first source creates the host, and a stop finding none has to know no source will.
    readonly Lock _starting = new();

    ISilenceableRecorderTransport? _transport;
    Func<string, bool>? _agentIsLive;
    Task<bool>? _everyRecoveryStopped;
    int _stopping;
    int _disposed;
    int _watchingProcesses;

    /// <param name="connect">Builds the transport, for the first source. Nothing connects before that.</param>
    /// <param name="housekeeping">Builds a recorder's housekeeping, given its source, its log, its own stop and its beat.</param>
    /// <param name="processExited">Whether a terminal source's process has gone, conclusively.</param>
    /// <param name="postSessionEnd">Posts a terminal session's end, given its source and the end.</param>
    /// <param name="history">Where the sources' history is also kept on this machine; null keeps none.</param>
    public DaemonRecorder(
            DaemonConfig config, CapacitorServer server, RecordingProbe serverRecords, Func<ISilenceableRecorderTransport> connect,
            Func<RecordedSource, Action<string>, Action, Action, IRecorderHousekeeping> housekeeping, TimeProvider time, ILogger<DaemonRecorder> logger,
            Func<ProcessIncarnation, bool>? processExited = null, Func<RecordedSource, JsonObject, Task<SessionEndDelivery>>? postSessionEnd = null,
            LocalHistory? history = null) {
        _closed        = _closing.Token;
        _config        = config;
        _server        = server;
        _serverRecords = serverRecords;
        _connect       = connect;
        _housekeeping  = housekeeping;
        _time          = time;
        _logger        = logger;
        _history       = history;
        _processExited  = processExited ?? (process => process.HasExited());
        _postSessionEnd = postSessionEnd ?? ((_, _) => Task.FromResult(SessionEndDelivery.Lost));

        _paths    = WatcherPaths.FromEnvironment(config.ConfigRoot);
        _claims   = new RecorderClaims(_paths.Directory, time, config.Name);
        _liveness = new WatcherLiveness(_paths, time);
        _list      = new RecordedSourceList(config.Store.StateDirectory(config.Name), logger);
        _inputLogs = new InputLogs(Path.Combine(config.Store.StateDirectory(config.Name), "input-logs"), time, history is not null, logger);
        _host      = new Lazy<RecorderHost>(CreateHost);

        serverRecords.SaidNo += () => _ = Task.Run(LetEverySourceGoAsync);
    }

    /// <summary>The daemon as it runs: one provider router and one connection for every recorder.</summary>
    public static DaemonRecorder Compose(
            DaemonConfig config, CapacitorServer server, ServerConnection connection, ICapacitorHttpClient http,
            HarnessRegistry harnesses, ILoggerFactory loggers, TimeProvider time,
            MachineAuth machine,
            TokenStore tokens) {
        var logger   = loggers.CreateLogger<DaemonRecorder>();
        var router   = new GitProviderRouter(time);
        var accounts = config.Accounts ?? Core.Accounts.AccountStore.Beside(config.Store);

        DaemonRecorder? recorder = null;

        recorder = new DaemonRecorder(
            config, server, connection.RecordingProbe,
            () => {
                WarnOfMissingTools(config, logger);

                var refusals = new BearerRefusalLog(report => logger.LogWarning("Server refused the recording connection's bearer — {Report}", report));
                var transport = new ServerRecorderTransport(
                    DaemonHub.Build(config, async () => refusals.Presenting((await connection.Credentials.ResolveAsync(default)).Bearer), refusals.Refused, loggers, time),
                    time, message => logger.LogInformation("{Message}", message), source => recorder!._claims.Keeps(source.Key));

                connection.SignInChanged += transport.Restart;

                return transport;
            },
            (source, log, stop, beat) => new RecorderHousekeeping(
                source.Recording, source.SkipTitle || !TitlesAllowed(config, logger, source.Recording), parentPid: null,
                new DaemonRecorderHost(config.ConfigRoot, harnesses.Of<CursorHarness>().Paths, config.KcapCliPath, GitHookProbe.FileIn(config.Home), time, stop, (session, vendor, path) => HandOffTitle(config, logger, session, vendor, path), log),
                config.ConfigRoot, config.Profiles, harnesses, http, router, time, accounts, config.Home, log, beat) {
                Carry = post => recorder!.CarryAsync(source.SessionId, post),
            },
            time, logger,
            postSessionEnd: (source, end) => new SessionEndPoster(
                    config.ConfigRoot, config.ServerUrl, http, time, message => logger.LogInformation("Recording {Key}: {Message}", source.Key, message),
                    (session, _) => StartCli(config, logger, session, GenerateWhatsDone, session))
                .PostAsync(source.SessionId, source.Vendor, end, repository: null, "Process-exit"),
            history: LocalHistory.IsOn
                ? new(config.ConfigRoot, () => HistoryIdentity.CurrentAsync(server, machine, tokens), new(config.Store),
                    path => new SqliteSessionHistory(path, time))
                : null);

        return recorder;
    }

    /// <summary>Runs each source's settling once its last attempt has ended, for a test that holds one back.</summary>
    internal Func<Func<Task>, Task>? Settling { get; init; }

    /// <summary>Whether this daemon takes new sources now. Read on every use: the server's answer goes with its connection,
    /// and what is already recording carries on without it.</summary>
    public bool Enabled => IsOn && _serverRecords.Answer == true;

    /// <summary>Whether recording is switched on here at all, whatever the server has said.</summary>
    public bool IsOn => _config.RecordHostedClaude;

    /// <summary>Recording is on and the server hasn't answered, or its answer went with a connection. Nothing that turns
    /// on what it supports can be decided yet, and the next answer settles it.</summary>
    public bool Undecided => IsOn && _serverRecords.Answer is null;

    /// <summary>Whether <paramref name="key"/> is this daemon's to record, and not on its way out.</summary>
    public bool Holds(string key) => _sources.TryGetValue(key, out var tracked) && !IsLeaving(tracked);

    /// <summary>Whether this daemon holds <paramref name="key"/> under a fresh claim of its own. A terminal source's claim
    /// goes stale through an outage, and a hook may then take it for a watcher.</summary>
    public bool HoldsFresh(string key) => Holds(key) && _claims.Read(key) is RecorderClaimState.DaemonFresh && _claims.Keeps(key);

    /// <summary>Whether a terminal session's process has gone, conclusively. Never signals it.</summary>
    public bool HasExited(ProcessIncarnation process) => _processExited(process);

    /// <summary>Whether the source <paramref name="key"/> names has ended with its process and waits out the grace for its
    /// session's end.</summary>
    internal bool AwaitsEnd(string key) => _sources.TryGetValue(key, out var tracked) && tracked.EndPending;

    /// <summary>The keys being recorded now.</summary>
    internal IReadOnlyCollection<string> ActiveKeys => _host.IsValueCreated ? _host.Value.ActiveKeys : [];

    /// <summary>Takes <paramref name="source"/>'s claim ahead of its agent process, so the process's first hook finds it.
    /// True when the claim is this daemon's; false leaves the source to whatever a hook starts, as it does for a source
    /// on its way out, whose next hook hands it over. A caller with a true answer follows with
    /// <see cref="StartForAgent"/>, or <see cref="ReleaseClaim"/> if the agent never ran.</summary>
    public async Task<bool> ClaimAsync(RecordedSource source, CancellationToken ct) {
        if (await EnterForLaunchAsync(source.Key, ct) is not { } gate) {
            LogClaimGaveUp(source.Key);

            return false;
        }

        using (gate) {
            if (!_sources.TryGetValue(source.Key, out var held)) return await TakeAsync(source, ct) is not null;

            // A restored source can still have the history kept ahead of it on the log that the launch starts over.
            // The source can end or be disabled during the wait, which takes no gate.
            return !IsLeaving(held) && await StopRecoveryAsync(source.Key, ct) && Holds(source.Key) && !IsDisabled(source);
        }
    }

    // A restore can hold a key's gate for a minute, and a launch doesn't wait that out. Null once the bound passes.
    async Task<IDisposable?> EnterForLaunchAsync(string key, CancellationToken ct) {
        using var bound  = new CancellationTokenSource(ClaimWait, _time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);

        try {
            return await _keys.EnterAsync(key, either.Token);
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            return null;
        }
    }

    /// <summary>Starts recording a source <see cref="ClaimAsync"/> claimed, with its agent published. A source the last
    /// daemon left is already being recorded, and is now this agent's, moved to where this agent writes it.</summary>
    public void StartForAgent(RecordedSource source) {
        if (!_sources.TryGetValue(source.Key, out var tracked) || IsLeaving(tracked)) return;

        if (tracked.Running) {
            // The host goes on tailing the path it was given until the move, and the entry says so meanwhile.
            var tailed = tracked.Source.TranscriptPath;

            tracked.Source   = source with { TranscriptPath = tailed };
            tracked.Restored = false;
            _list.TryAdd(tracked.Source);

            if (tailed != source.TranscriptPath) _ = MoveAsync(tracked, source);

            return;
        }

        Start(tracked);
    }

    /// <summary>The input log of a source <see cref="ClaimAsync"/> claimed, for the agent process about to start. Stamping
    /// starts again from the transcript's next line: the process before, if any, has gone and can add no row</summary>
    public InputLog InputLogForNewProcess(RecordedSource source) {
        _unclaimedLogs.TryRemove(source.Key, out _);

        var log = _inputLogs.Open(source.Key);
        log.ResetForNewProcess(CompleteLines(source.TranscriptPath));

        return log;
    }

    /// <summary>The input log of a launch this daemon left to its hook, so a session the hook hands over is stamped too.
    /// Null for a session a person disabled, which is never taken, and for one this daemon still records, such as a
    /// resumed session whose last process is still draining: that source stamps its last rows from the log, and deletes
    /// it as it settles. History still being kept ahead of the server's answer reads the log as well. The agent's exit
    /// deletes a log no hook's hand-over took.</summary>
    public async Task<InputLog?> InputLogForUnclaimedLaunchAsync(RecordedSource source, CancellationToken ct) {
        if (source.AgentId is not { } agentId || IsDisabled(source)) return null;
        if (await EnterForLaunchAsync(source.Key, ct) is not { } gate) return null;

        using (gate) {
            if (_sources.ContainsKey(source.Key)) return null;

            if (!await StopRecoveryAsync(source.Key, ct) || IsDisabled(source)) return null;

            var log = _inputLogs.Open(source.Key);
            log.ResetForNewProcess(CompleteLines(source.TranscriptPath), claimed: false);
            _unclaimedLogs[source.Key] = agentId;

            return log;
        }
    }

    /// <summary>Lets go of what a launch that never ran took: its claim, or the log it opened without one.</summary>
    public void ReleaseLaunch(LaunchRecording launch) {
        if (launch.Claimed) ReleaseClaim(launch.Source);
        else if (launch.Source.AgentId is { } agentId) _ = DeleteUnclaimedLogAsync(launch.Source.Key, agentId);
    }

    // Under the key's gate, so a hand-over is either over, or still to come and finds no log.
    async Task DeleteUnclaimedLogAsync(string key, string agentId) {
        using var _ = await _keys.EnterAsync(key, CancellationToken.None);

        if (_unclaimedLogs.TryRemove(KeyValuePair.Create(key, agentId)) && !_sources.ContainsKey(key)) _inputLogs.Delete(key);
    }

    // Claude writes the file as this reads it.
    static int CompleteLines(string transcriptPath) {
        try {
            using var stream = new FileStream(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[64 * 1024];
            var lines  = 0;

            for (int read; (read = stream.Read(buffer)) > 0;) lines += buffer.AsSpan(0, read).Count((byte)'\n');

            return lines;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return 0;
        }
    }

    /// <summary>Lets go of a claim whose agent never ran. A source already running stays: it came from the last daemon,
    /// and a failed launch says nothing about what it has yet to send.</summary>
    public void ReleaseClaim(RecordedSource source) {
        if (_sources.TryGetValue(source.Key, out var tracked) && !tracked.Running) Forget(tracked);
    }

    /// <summary>Records a source a hook handed over, such as a subagent's, a session a hosted agent moved to, or a
    /// terminal session's. False when it can't: the hook then starts a watcher.</summary>
    public async Task<bool> TryRecordAsync(RecordedSource source, CancellationToken ct) {
        while (true) {
            Tracked? held;

            using (await _keys.EnterAsync(source.Key, ct)) {
                if (!_sources.TryGetValue(source.Key, out held)) return await TakeAsync(source, ct) is { } taken && Start(taken);

                if (held.Disabled) return false;
                if (!IsLeaving(held)) return true;
            }

            await held.Settled.Task.WaitAsync(ct);
        }
    }

    /// <summary>Moves a source to where its transcript turned out to be. Claude's project directory is computed ahead of
    /// the launch, and a path it spells differently would otherwise be tailed for ever with the session unrecorded.</summary>
    public async Task ObserveTranscriptAsync(RecordedSource found) {
        if (!_sources.TryGetValue(found.Key, out var tracked) || tracked.Source.TranscriptPath == found.TranscriptPath) return;
        if (File.Exists(tracked.Source.TranscriptPath)) return;

        await MoveAsync(tracked, found with { SkipTitle = tracked.Source.SkipTitle });
    }

    // One restart, and the server's position carries the source on from where it was. Under the agent's gate, which its
    // finish takes too, so the two never interleave: an agent finished by the time the replacement is up has that tail
    // drained, and nothing of it goes on recording. Known to the agent's finish from before the gate, which waits for it.
    async Task MoveAsync(Tracked from, RecordedSource to) {
        // A terminal session has no agent to finish, so its own key stands in and no agent's finish waits on it.
        var agent = to.AgentId ?? to.Key;
        var done  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _moves[done.Task] = agent;

        try {
            using var gate = await _agentGates.EnterAsync(agent, CancellationToken.None);

            LogTranscriptMoved(to.Key, to.TranscriptPath);
            await FinishAsync(to.Key, CancellationToken.None);

            if (!await TryRecordAsync(to, CancellationToken.None) || !from.AgentFinished) return;

            if (_sources.TryGetValue(to.Key, out var replacement) && replacement.Source.AgentId == to.AgentId) {
                replacement.AgentFinished = true;
                await FinishQuietlyAsync(to.Key, CancellationToken.None);
            }
        } finally {
            _moves.TryRemove(done.Task, out var _);
            done.SetResult();
        }
    }

    /// <summary>Makes the final drain of the source <paramref name="key"/> names and lets it go. Off the caller's thread,
    /// because a cancel runs the drain up to its first real wait, and <paramref name="ct"/> bounds only the waiting: the
    /// drain carries on without it.</summary>
    /// <returns>Whether this daemon held the source and it finished.</returns>
    /// <param name="hurried">The caller won't wait long, as a hook doesn't.</param>
    public async Task<bool> FinishAsync(string key, CancellationToken ct, bool hurried = false) {
        if (!_sources.TryGetValue(key, out var tracked) || !MayFinish(tracked)) return false;

        await Task.Run(() => _host.Value.FinishAsync(key, ct, hurried), CancellationToken.None);
        await tracked.Settled.Task.WaitAsync(ct);

        return true;
    }

    /// <summary>A hook's ask for the final drain of the source <paramref name="key"/> names. A source whose process exited
    /// first has had its last drain, so the exited process's own late hook is answered once that is done, the source
    /// following first a run that has resumed the session meanwhile. A hook from
    /// another process is a resumed run's, whose lines came after that drain: the source follows that process and finishes
    /// for it, unless it is a run the source already followed away from. A hook from a process other than the one a
    /// running source follows is not that run's, and ends nothing.</summary>
    /// <param name="from">The process the hook runs under, when it said.</param>
    public async Task<bool> FinishForHookAsync(string key, ProcessIncarnation? from, CancellationToken ct) {
        for (var followed = false;; followed = true) {
            if (!_sources.TryGetValue(key, out var tracked)) return false;

            if (tracked.Ended is not EndedBy.Process) {
                // The exited run's late hook after a follow, whose end the follow settled: the session went on.
                if (from is not null && tracked.Source.Process is { } follows && from != follows) return true;

                // Declined, it takes nothing from the exit that may yet end the source.
                if (!MayFinish(tracked)) return false;

                // The exited run's own hook can beat the process check to a resumed run's SessionStart. The session went
                // on, so the source follows that run rather than ending with this one.
                if (from is not null && from == tracked.Source.Process && TryFollowClaimant(tracked, from)) return true;

                if (tracked.TryEnd(EndedBy.Hook) || tracked.Ended is not EndedBy.Process) return await FinishAsync(key, ct, hurried: true);
            }

            await tracked.LastAttemptDone.Task.WaitAsync(ct);

            if (followed || tracked.Source.SubagentId is not null) return true;

            // The exited run's own hook can come after a resumed run's SessionStart and before the grace looks again. The
            // session went on, so that run owes no end, and an end this hook posted would land after the resumed start.
            if (from == tracked.Source.Process) {
                if (LiveClaimant(tracked.Source, besides: from) is { } resumed) await FollowAsync(tracked, resumed);

                return true;
            }

            // One that can't say which process it ran under is taken for the exited one's own, which posts the end: the
            // daemon posts none for that run.
            if (from is null) {
                if (tracked.Source.Process is { } exited) SessionEndRecord.Settle(_paths, tracked.Source.SessionId, exited, _time.GetUtcNow());

                return true;
            }

            // A run this source followed away from: following it back would settle the end of the run that exited since.
            if (SessionEndRecord.IsSettled(_paths, tracked.Source.SessionId, from)) return true;

            await FollowAsync(tracked, from);
        }
    }

    bool MayFinish(Tracked tracked) => Volatile.Read(ref _stopping) == 0 && tracked is { Running: true, Disabled: false };

    /// <summary>Finishes every source of an exited agent, within <paramref name="budget"/>, once: a second call on the
    /// way through a teardown spends none of it on a drain already asked for. Never throws, and what the budget cuts off
    /// carries on: a tail landing behind the session's end reactivates it, and the server's sweep closes it again once
    /// the source has detached.</summary>
    public async Task FinishAgentAsync(string agentId, TimeSpan budget) {
        foreach (var key in _unclaimedLogs.Where(entry => entry.Value == agentId).Select(entry => entry.Key).ToArray())
            _ = DeleteUnclaimedLogAsync(key, agentId);

        try {
            await FinishUnderGateAsync(agentId).WaitAsync(budget, _time);
        } catch (TimeoutException) {
            // The bound passed, and the finish carries on.
        }
    }

    // Under the agent's gate, so a move of its source is either over, its replacement the current source, or still to
    // come, and it then finds the source it moves from finished. The drains are waited for outside the gate, which a
    // second ask on the way through a teardown would otherwise spend its budget on.
    async Task FinishUnderGateAsync(string agentId) {
        Task[] finishing;

        using (await _agentGates.EnterAsync(agentId, CancellationToken.None)) {
            var keys = _sources.Where(source => source.Value.Source.AgentId == agentId && source.Value is { Running: true, AgentFinished: false, Disabled: false })
                .Select(source => source.Key).ToArray();

            foreach (var tracked in keys.Select(key => _sources.GetValueOrDefault(key)).OfType<Tracked>()) tracked.AgentFinished = true;

            finishing = [.. keys.Select(key => FinishQuietlyAsync(key, CancellationToken.None))];
        }

        await Task.WhenAll(finishing);

        // A move admitted behind this waits for the same old source and then drains its replacement's tail, and the
        // session's end follows this finish.
        while (_moves.Where(move => move.Value == agentId).Select(move => move.Key).ToArray() is { Length: > 0 } moving) await Task.WhenAll(moving);
    }

    /// <summary>Picks up what the last daemon left: each source from the line the server answers with, unless a live
    /// watcher holds it now. With recording off it lets all of it go, because a claim nobody is coming back for would
    /// keep a resumed session's hooks from starting a watcher. So it does with a source the capture scope doesn't put in
    /// scope as a launch would: one in scope when its hook handed it over needn't be now, and its next hook hands it over
    /// again. With no answer from the server by <see cref="AnswerWait"/> nothing is decided, and the answer does this when
    /// it lands; local history needs no server, so it goes on meanwhile. <see cref="SettleRestoredAsync"/> finishes what this lets go of.</summary>
    /// <param name="currentScope">Read only with something to pick up.</param>
    public async Task RestoreAsync(Func<Task<RecordingScope>> currentScope, CancellationToken ct) {
        var left = _list.Load();

        SessionEndRecord.Prune(_paths, _time.GetUtcNow(), left.Select(source => source.SessionId));
        _inputLogs.Reap(session => DisabledSessions.IsDisabledByPerson(session, _config.ConfigRoot), left.Select(source => source.Key));

        if (left.Count == 0) return;

        if (await ServerRecordsAsync(ct) is not { } records) {
            LogRestoreUnanswered(left.Count);

            var closing = _closing.Token;
            _ = Task.Run(() => RestoreOnAnswerAsync(currentScope, closing), CancellationToken.None);

            return;
        }

        await RestoreLeftAsync(left, records, currentScope, ct);
    }

    async Task RestoreLeftAsync(IReadOnlyList<RecordedSource> left, bool records, Func<Task<RecordingScope>> currentScope, CancellationToken ct) {
        var scope = await currentScope();

        // One verdict per checkout, since each can ask git: a session's subagents share its directory.
        var verdicts = records
            ? left.GroupBy(source => source.Cwd ?? "", StringComparer.Ordinal)
                .ToDictionary(checkout => checkout.Key, checkout => scope.Verdict(checkout.First().Cwd), StringComparer.Ordinal)
            : null;

        await Task.WhenAll(left.Select(async source => {
            if (verdicts is not null && await verdicts[source.Cwd ?? ""] == CaptureVerdict.InScope) await RestoreOneAsync(source, ct);
            else await LetGoAsync(source, scope, ct);
        }));
    }

    // The probe keeps asking past the boot's wait, so the answer can land long after the settling.
    async Task RestoreOnAnswerAsync(Func<Task<RecordingScope>> currentScope, CancellationToken closing) {
        try {
            await RecoverLocallyAsync(currentScope, closing);

            var records = await _serverRecords.Answered.WaitAsync(closing);
            if (Volatile.Read(ref _stopping) != 0) return;

            await RestoreLeftAsync(_list.Load(), records, currentScope, closing);

            if (Volatile.Read(ref _agentIsLive) is { } agentIsLive) await SettleRestoredAsync(agentIsLive);
        } catch (OperationCanceledException) {
            // The daemon is closing, and the next boot has the list.
        } catch (Exception ex) {
            LogLateRestoreFailed(ex);
        }
    }

    async Task RecoverLocallyAsync(Func<Task<RecordingScope>> currentScope, CancellationToken closing) {
        if (_history is not { } history) return;

        try {
            var scope = await currentScope();

            foreach (var source in _list.Load()) {
                if (await scope.Verdict(source.Cwd) != CaptureVerdict.InScope) continue;

                using var _ = await _keys.EnterAsync(source.Key, closing);

                Recover(source, history);
            }
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            LogLocalRecoveryFailed(ex);
        }
    }

    void Recover(RecordedSource source, LocalHistory history) =>
        KeepLocally(source, (isOurs, stop) =>
            history.KeepAsync(source.Recording, StamperOf(source), _time, _server, message => LogRecorder(source.Key, message), isOurs, stop));

    // Under the key's gate. The source's claim is left unbeaten, or was let go of, so a hook can still take the source for a
    // watcher, and that ends this.
    void KeepLocally(RecordedSource source, Func<Func<bool>, CancellationToken, Task> keep) {
        bool IsOurs() => (_claims.Holder(source.Key) is not { } holder || holder == _config.Name) && !_liveness.PidAlive(source.Key);

        lock (_starting) {
            if (Volatile.Read(ref _stopping) != 0 || _sources.ContainsKey(source.Key) || IsDisabled(source) || !IsOurs()) return;

            // One that would not stop stays the one every later stop waits for. The source is still listed for the next boot.
            if (_recoveries.ContainsKey(source.Key)) return;

            _recoveries[source.Key] = new LocalRecovery(source, stop => keep(IsOurs, stop), Ended, _closed);
        }

        // Under the lock, so not ahead of its own entry.
        void Ended(LocalRecovery recovery) {
            lock (_starting) _recoveries.TryRemove(KeyValuePair.Create(source.Key, recovery));
        }
    }

    /// <summary>Before anything else records the source or starts its input log over.</summary>
    /// <returns>False when it had not stopped within <see cref="RecoveryStopBound"/>. It commits nothing over whoever
    /// opens the source next, but may still ask the input log about a line.</returns>
    async Task<bool> StopRecoveryAsync(string key, CancellationToken ct) {
        if (!_recoveries.TryGetValue(key, out var recovery)) return true;

        try {
            await recovery.StopAsync().WaitAsync(RecoveryStopBound, _time, ct);

            return true;
        } catch (TimeoutException) {
            LogRecoveryStillStopping(key);

            return false;
        }
    }

    // One bound for the daemon's whole end, which asks twice.
    Task<bool> StopEveryRecoveryAsync() {
        lock (_starting) return _everyRecoveryStopped ??= StopRecoveriesAsync(_ => true, ShutdownBound);
    }

    /// <summary>One that outlasts <paramref name="bound"/> stays in <see cref="_recoveries"/>, so that asking again waits for
    /// it again.</summary>
    /// <returns>False when one had not stopped within <paramref name="bound"/>.</returns>
    async Task<bool> StopRecoveriesAsync(Func<RecordedSource, bool> which, TimeSpan bound) {
        try {
            await Task.WhenAll(_recoveries.Values.Where(recovery => which(recovery.Source)).Select(recovery => recovery.StopAsync())).WaitAsync(bound, _time);

            return true;
        } catch (TimeoutException) {
            return false;
        }
    }

    async Task<bool?> ServerRecordsAsync(CancellationToken ct) {
        if (!_config.RecordHostedClaude) return false;

        try {
            return await _serverRecords.Answered.WaitAsync(AnswerWait, _time, ct);
        } catch (TimeoutException) {
            return null;
        }
    }

    /// <summary>Finishes each restored source whose agent didn't come back, or whose terminal process has gone, once the
    /// boot's resumes have run. One let go of that has nothing running it has no hook coming and nothing to drain it, so it
    /// is marked for import, which is all that says its tail was lost.</summary>
    public async Task SettleRestoredAsync(Func<string, bool> agentIsLive) {
        Volatile.Write(ref _agentIsLive, agentIsLive);

        foreach (var tracked in _sources.Values.Where(source => source.Restored && !IsRunning(source.Source, agentIsLive))) {
            if (tracked.Source.Process is { } process) EndOrFollow(tracked, process);
            else _ = FinishQuietlyAsync(tracked.Source.Key, CancellationToken.None);
        }

        while (_letGo.TryDequeue(out var left)) await SettleLetGoAsync(left.Source, left.InScope, left.MayImport, agentIsLive);
    }

    /// <summary>Stops every source of a session a person disabled, its subagents' included, where each stands, for
    /// <c>kcap disable</c>. From here the session sends nothing: the transport refuses it ahead of the connection, so a
    /// source in a backoff, a final drain or stuck where no token reaches can't send when it comes round. What this can't
    /// recall is a call already made, so it waits for those within <see cref="DisableBound"/>, and the answer is all the
    /// command has to go on. Takes no key's gate, because a restore can hold one for a minute.</summary>
    public async Task<RecordingDisable> DisableSessionAsync(string sessionId, CancellationToken ct) {
        var session = SessionIds.Canonical(sessionId);
        var held    = _sources.Values.Where(tracked => SessionIds.Canonical(tracked.Source.SessionId) == session).ToArray();

        if (session is null) return RecordingDisable.NotHeld;

        var recoveries = StopRecoveriesAsync(source => SessionIds.Canonical(source.SessionId) == session, DisableBound);

        if (held.Length == 0) {
            // Beside the recoveries, so the two share the bound.
            var settled = SettledAsync(session, ct);

            return await recoveries ? await settled : RecordingDisable.StillStopping;
        }

        // Under the lock a source starts under, so each of these is running by now or never will be.
        lock (_starting) {
            foreach (var tracked in held) tracked.Disabled = true;
        }

        var silenced = _host.IsValueCreated ? _transport!.SilenceAsync(session) : Task.FromResult(true);
        var ended    = new List<Task> { silenced };

        foreach (var tracked in held) {
            if (tracked.Running) {
                ended.Add(_host.Value.AbandonAsync(tracked.Source.Key));
                LetGoOfClaim(tracked.Source.Key);
                _list.Remove(tracked.Source.Key);
            } else {
                Forget(tracked);
            }
        }

        DiscardSpool(session);

        try {
            await Task.WhenAll(ended).WaitAsync(DisableBound, _time, ct);

            if (!await recoveries) return RecordingDisable.StillStopping;

            return await silenced ? RecordingDisable.Stopped : RecordingDisable.SendInFlight;
        } catch (TimeoutException) {
            return await recoveries && ended.All(task => task == silenced || task.IsCompleted) ? RecordingDisable.SendInFlight : RecordingDisable.StillStopping;
        }
    }

    /// <summary>A later run of the command, with nothing left here to stop: what an earlier one left on its way has had its
    /// answer by the time this answers <see cref="RecordingDisable.NotHeld"/>, so the deletion after it covers it. One that
    /// lost its answer stays a send that may have landed.</summary>
    async Task<RecordingDisable> SettledAsync(string session, CancellationToken ct) {
        if (!_host.IsValueCreated) return RecordingDisable.NotHeld;

        try {
            // The transport keeps the session's silence, so a send that lost its answer is still known as one.
            return await _transport!.SilenceAsync(session).WaitAsync(DisableBound, _time, ct) ? RecordingDisable.NotHeld : RecordingDisable.SendInFlight;
        } catch (TimeoutException) {
            return RecordingDisable.SendInFlight;
        }
    }

    /// <summary>Stops every source for a shutdown, within <see cref="ShutdownBound"/>. The next boot picks up what
    /// <paramref name="keeps"/> says is coming back, every terminal source, and what didn't finish: a stuck source hears no
    /// callback, so its claim and list entry stay. A terminal source whose process is still running resumes there, and one
    /// whose process has gone gets its session's end there.</summary>
    /// <param name="keeps">Whether an agent resumes under the next daemon.</param>
    public async Task StopAsync(Func<string, bool> keeps, CancellationToken ct) {
        lock (_starting) Interlocked.Exchange(ref _stopping, 1);

        // Beside the host's stop, so the two share the bound.
        var recoveries = StopEveryRecoveryAsync();

        if (_host.IsValueCreated) await _host.Value.StopAllAsync(ShutdownBound, ct);
        await recoveries;

        if (!_host.IsValueCreated) return;

        var stuck = _host.Value.ActiveKeys.ToHashSet(StringComparer.Ordinal);

        foreach (var tracked in _sources.Values.Where(tracked => tracked.Running && !stuck.Contains(tracked.Source.Key))) {
            // Its end hasn't been decided: the next boot picks the source up, finds its process gone and decides it.
            if (tracked.EndPending) {
                tracked.Settled.TrySetResult();

                continue;
            }

            if (tracked.Source.Process is not null || IsRunning(tracked.Source, keeps)) {
                if (tracked.Drained) _list.TryAdd(tracked.Source with { Drained = true });
                tracked.Settled.TrySetResult();
            } else {
                Forget(tracked);
            }
        }
    }

    public async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        await _closing.CancelAsync();
        await StopEveryRecoveryAsync();

        if (_transport is IAsyncDisposable transport) await transport.DisposeAsync();

        _closing.Dispose();
    }

    // A housekeeping post is the session's as much as its hub calls are, so a disable refuses and waits for it as for them.
    Task CarryAsync(string sessionId, Func<Task> post) => _transport is { } transport ? transport.CarryAsync(sessionId, post) : post();

    RecorderHost CreateHost() {
        _transport = _connect();

        return new RecorderHost(_transport, StamperFor, ContextFor, _time, _claims, OnAttemptEnded, KeepsClaimOffline);
    }

    /// <summary>Only a hosted Claude agent's own transcript has messages this daemon wrote, and only once a launch, or
    /// the last daemon, has given it a log</summary>
    internal IRowStamper StamperFor(RecordingSource source) =>
        _sources.TryGetValue(source.Key, out var tracked) ? StamperOf(tracked.Source) : new NoStamps();

    IRowStamper StamperOf(RecordedSource source) =>
        source is { AgentId: not null, SubagentId: null, Vendor: "claude" }
     && _inputLogs.Find(source.Key) is { } log
            ? new InputLogStamper(log, new PersonRows(TranscriptProjection.For("claude")!, source.SessionId, "claude"))
            : new NoStamps();

    // A hosted source stays this daemon's through an outage, or it would go to a watcher and lose its stamps for good.
    bool KeepsClaimOffline(RecordingSource source) => !_sources.TryGetValue(source.Key, out var tracked) || !tracked.Source.IsTerminal;

    // An agent this daemon runs, or a terminal process still running. A terminal source with no process has nothing left.
    bool IsRunning(RecordedSource source, Func<string, bool> agentIsLive) =>
        source.Process is { } process ? !_processExited(process) : source.AgentId is { } agentId && agentIsLive(agentId);

    // Housekeeping beats through its attempt, so a long pass counts as the source's and stops beating the claim once the host
    // gives that attempt up.
    RecorderContext ContextFor(RecordingSource source, Action beat) {
        var recorded = _sources[source.Key].Source;

        void Log(string message) => LogRecorder(source.Key, message);

        return new RecorderContext(
            _server, _housekeeping(recorded, Log, () => _ = FinishQuietlyAsync(source.Key, CancellationToken.None), beat), _time, Log, static () => { }) {
            History = _history,
        };
    }

    // Under the key's gate. Tracked before the host can hear of it, because the host's first context reads it.
    async Task<Tracked?> TakeAsync(RecordedSource source, CancellationToken ct) {
        // A launch would start the log over. Without the claim a hook's watcher can have the source instead.
        if (!await StopRecoveryAsync(source.Key, ct)) {
            await LetGoOfOwnClaimAsync(source.Key, ct);

            return null;
        }

        for (var attempt = 1; attempt <= TakeAttempts; attempt++) {
            switch ((await TakeOnceAsync(source)).Outcome) {
                case ClaimOutcome.Taken when _list.TryAdd(source):
                    _unclaimedLogs.TryRemove(source.Key, out _);

                    return _sources[source.Key] = new Tracked(source);
                case ClaimOutcome.Taken:
                    _claims.Release(source.Key);

                    return null;
                case ClaimOutcome.HeldByWatcher or ClaimOutcome.Disabled: return null;
            }

            if (attempt < TakeAttempts) await Task.Delay(TakeRetryGap, _time, ct);
        }

        return null;
    }

    /// <returns>How it went, and whether the claim on disk was already this daemon's.</returns>
    async Task<(ClaimOutcome Outcome, bool WasOwn)> TakeOnceAsync(RecordedSource source) {
        if (IsDisabled(source)) return (ClaimOutcome.Disabled, false);

        var key = source.Key;

        // What stays if the lock is never taken: a lost lock says nothing about who holds the source.
        var outcome = ClaimOutcome.Contended;
        var wasOwn  = false;

        try {
            await _liveness.WithSpawnLock(key, () => {
                wasOwn = _claims.Holder(key) == _config.Name;

                // Any live pid, a wedged one's too: a claim would stop a hook from reaping it or stopping it, and it could
                // still send. One this daemon left from before goes here, while nothing can take the key in between.
                outcome = _liveness.PidAlive(key) ? ClaimOutcome.HeldByWatcher
                    : _claims.TryTake(key, _config.Name, isHosted: !source.IsTerminal) ? ClaimOutcome.Taken
                    : ClaimOutcome.Contended;

                if (outcome is ClaimOutcome.HeldByWatcher) _claims.ReleaseIfHeldBy(key, _config.Name);

                return Task.CompletedTask;
            });
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            LogClaimFailed(ex, key);
        }

        return (outcome, wasOwn);
    }

    // The claim goes now, for the hooks of what is resuming. The entry stays until the settling, so a kill ahead of that
    // leaves the next boot the same decision.
    async Task LetGoAsync(RecordedSource source, RecordingScope scope, CancellationToken ct) {
        using var _ = await _keys.EnterAsync(source.Key, ct);

        await StopRecoveryAsync(source.Key, ct);

        if (_sources.ContainsKey(source.Key)) return;

        if (IsDisabled(source)) {
            await ForgetDisabledAsync(source, ct);

            return;
        }

        await LetGoOfOwnClaimAsync(source.Key, ct);

        if (scope.Readable) {
            var inScope = _history is not null && await scope.Verdict(source.Cwd) == CaptureVerdict.InScope;
            _letGo.Enqueue((source, inScope, scope.MayImport(source.Cwd)));
        }
        else LogScopeUnreadable(source.Key);
    }

    async Task SettleLetGoAsync(RecordedSource source, bool inScope, bool mayImport, Func<string, bool> agentIsLive) {
        using var _ = await _keys.EnterAsync(source.Key, CancellationToken.None);

        // A hook got here first, and the entry is its recorder's.
        if (_sources.ContainsKey(source.Key)) return;

        if (IsDisabled(source)) {
            await ForgetDisabledAsync(source, CancellationToken.None);

            return;
        }

        var isOver = !IsRunning(source, agentIsLive) && !_liveness.PidAlive(source.Key);

        if (isOver && mayImport && !source.Drained) MarkForImport(source);

        if (isOver && inScope && _history is { } history) KeepToEnd(source with { Drained = source.Drained || mayImport }, history);
        else _list.Remove(source.Key);
    }

    /// <summary>Has local history read what an ended source wrote last, which no recorder is coming for. The source stays
    /// listed until then, so the next boot goes on with what this one doesn't get to.</summary>
    void KeepToEnd(RecordedSource source, LocalHistory history) {
        _list.TryAdd(source);

        KeepLocally(source, async (isOurs, stop) => {
            // Ahead of whoever takes the source next, who waits for this before listing it.
            if (await history.KeepToEndAsync(source.Recording, StamperOf(source), _time, _server, message => LogRecorder(source.Key, message), isOurs, stop))
                _list.Remove(source.Key);
        });
    }

    // Nothing of it is left to pick up: no mark, which would ask for what the person deleted to be sent again.
    async Task ForgetDisabledAsync(RecordedSource source, CancellationToken ct) {
        LogDisabled(source.Key);

        await LetGoOfOwnClaimAsync(source.Key, ct);
        _list.Remove(source.Key);
        DiscardSpool(source.SessionId);
    }

    // Read and deleted under the spawn lock a take holds, or the claim deleted can be one another daemon has just taken.
    // A lock still held after the retries leaves the claim: nothing here beats it, so it goes stale and a hook takes it.
    async Task LetGoOfOwnClaimAsync(string key, CancellationToken ct) {
        for (var attempt = 1; attempt <= TakeAttempts; attempt++) {
            var locked = false;

            try {
                await _liveness.WithSpawnLock(key, () => {
                    locked = true;
                    _claims.ReleaseIfHeldBy(key, _config.Name);

                    return Task.CompletedTask;
                });
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                LogClaimFailed(ex, key);

                return;
            }

            if (locked) return;
            if (attempt < TakeAttempts) await Task.Delay(TakeRetryGap, _time, ct);
        }
    }

    bool IsDisabled(RecordedSource source) => DisabledSessions.IsDisabledByPerson(source.SessionId, _config.ConfigRoot);

    // Its answer is for a command waiting on it, and nobody is here.
    void Silence(string session) => _ = _transport?.SilenceAsync(session);

    void DiscardSpool(string session) =>
        new TranscriptSpool(_server.Config, _time, _server.Url) { FailureLog = message => LogRecorder(session, message) }.Discard(session);

    void MarkForImport(RecordedSource source) {
        try {
            var spool = new TranscriptSpool(_server.Config, _time, _server.Url) { FailureLog = message => LogRecorder(source.Key, message) };

            if (spool.MarkNeedsImport(source.SessionId, "its daemon stopped before the final drain, and its agent did not come back"))
                LogMarkedForImport(source.Key);
        } catch (Exception ex) {
            LogMarkFailed(ex, source.Key);
        }
    }

    // A server without WatcherDetach can't stop a source, and each would re-register on it regardless, so a definite no
    // ends them. With its claim gone a source is its hooks' again.
    async Task LetEverySourceGoAsync() {
        await Task.WhenAll(_sources.Values.ToArray().Select(tracked => tracked.Running ? FinishQuietlyAsync(tracked.Source.Key, CancellationToken.None) : LetGoUnstartedAsync(tracked)));
    }

    async Task LetGoUnstartedAsync(Tracked tracked) {
        using var _ = await _keys.EnterAsync(tracked.Source.Key, CancellationToken.None);

        if (!tracked.Running) Forget(tracked);
    }

    async Task RestoreOneAsync(RecordedSource source, CancellationToken ct) {
        using var _ = await _keys.EnterAsync(source.Key, ct);

        // Stopped or not: the log goes on as it was, and both get the same answer from it.
        await StopRecoveryAsync(source.Key, ct);

        // A launch or a hook got here first, and this entry is that source's own.
        if (_sources.ContainsKey(source.Key)) return;

        var started = _time.GetTimestamp();

        while (true) {
            var (outcome, wasOwn) = await TakeOnceAsync(source);

            if (outcome is ClaimOutcome.Disabled) {
                await ForgetDisabledAsync(source, ct);

                return;
            }

            if (outcome is ClaimOutcome.Taken) {
                // What it sends from here is unsent again, so a kill behind this can't read as drained.
                var resumed = source with { Drained = false };
                if (source.Drained) _list.TryAdd(resumed);

                // A claim gone while this daemon was down was taken by a hook, which recorded the session from there and
                // posted whatever end it had.
                Start(_sources[source.Key] = new Tracked(resumed) { Restored = true, MayPostEnd = wasOwn });

                return;
            }

            if (outcome is ClaimOutcome.HeldByWatcher || _time.GetElapsedTime(started) >= RestoreWindow) {
                LogNotRestored(source.Key, outcome);

                // With no entry nothing would beat it.
                await LetGoOfOwnClaimAsync(source.Key, ct);
                _list.Remove(source.Key);

                return;
            }

            await Task.Delay(RestoreRetryGap, _time, ct);
        }
    }

    // A source past its agent's exit or its own last attempt. Its finish can't be called back, so whoever comes for its
    // key finds it gone rather than adopting something about to drop.
    static bool IsLeaving(Tracked tracked) => tracked.Ending || tracked.AgentFinished || tracked.Disabled;

    bool Start(Tracked tracked) {
        var source = tracked.Source;

        try {
            lock (_starting) {
                if (Volatile.Read(ref _stopping) == 0 && !tracked.Disabled && !IsDisabled(source) && _host.Value.TryAdd(source.Recording)) {
                    tracked.Running = true;
                    Warm(source);
                    if (source.Process is not null) WatchProcesses();

                    return true;
                }
            }
        } catch (Exception ex) {
            LogStartFailed(ex, source.Key);
        }

        // Nothing will record this source, so nothing may claim it.
        Forget(tracked);

        return false;
    }

    // Started with the first terminal source, so a daemon recording none runs nothing for it.
    void WatchProcesses() {
        if (Interlocked.Exchange(ref _watchingProcesses, 1) != 0) return;

        var closing = _closing.Token;
        _ = Task.Run(() => WatchProcessesAsync(closing), CancellationToken.None);
    }

    async Task WatchProcessesAsync(CancellationToken closing) {
        while (true) {
            try {
                await Task.Delay(ProcessCheck, _time, closing);
            } catch (OperationCanceledException) {
                return;
            }

            try {
                FinishExitedProcesses();
            } catch (Exception ex) {
                LogProcessCheckFailed(ex);
            }
        }
    }

    /// <summary>Finishes each terminal source whose process has gone, as an agent's exit finishes a hosted one. A session
    /// end hook normally gets there first; this is for a process that exits without one, which would otherwise be recorded
    /// for ever. The process is only looked at, never signalled.</summary>
    internal void FinishExitedProcesses() {
        foreach (var tracked in _sources.Values) {
            if (tracked.Source.Process is not { } process || !tracked.Running || IsLeaving(tracked) || !_processExited(process)) continue;

            EndOrFollow(tracked, process);
        }
    }

    // A session resumed in another process runs on there, and that process's next hook may be minutes away. The exited
    // run owes no end, so its late hook finds that settled. One the list can't record would be left out of it for good,
    // so it goes, as a follow that can't start does, and the resumed run's hooks take the session.
    void EndOrFollow(Tracked tracked, ProcessIncarnation process) {
        if (!TryFollowClaimant(tracked, process)) EndExited(tracked, process);
    }

    // False when no other live process has claimed the session, and nothing has changed.
    bool TryFollowClaimant(Tracked tracked, ProcessIncarnation process) {
        if (tracked.Source.SubagentId is not null || LiveClaimant(tracked.Source, besides: process) is not { } claimant) return false;

        LogFollowed(tracked.Source.Key, process.Pid, claimant.Pid);
        SessionEndRecord.Settle(_paths, tracked.Source.SessionId, process, _time.GetUtcNow());
        tracked.Source     = tracked.Source with { Process = claimant };
        tracked.MayPostEnd = true;

        if (!_list.TryAdd(tracked.Source) && tracked.TryEnd(EndedBy.Itself)) {
            LogFollowUnlisted(tracked.Source.Key);
            _ = FinishQuietlyAsync(tracked.Source.Key, CancellationToken.None);
        }

        return true;
    }

    // Whoever ends a source first decides how: this exit loses to a hook or a server stop already under way.
    void EndExited(Tracked tracked, ProcessIncarnation process) {
        if (!tracked.TryEnd(EndedBy.Process)) return;

        LogProcessExited(tracked.Source.Key, process.Pid);
        tracked.AgentFinished = true;
        _ = FinishQuietlyAsync(tracked.Source.Key, CancellationToken.None);
    }

    // The session is running in a live process its hooks claimed, which may be another than the one this source follows.
    // A process ending now still has its note, and the first live note read can be its own: one named in besides is
    // passed over, so any other claimant is found. So is a run whose end is settled: it was followed away from, and
    // following it back would settle the run that left it too, with neither left to post the end.
    ProcessIncarnation? LiveClaimant(RecordedSource source, ProcessIncarnation? besides = null) =>
        SessionId.Parse(source.SessionId) is { } session
            ? new AgentSessionNotes(_config.ConfigRoot).LiveClaimant(session, (pid, token) =>
                new ProcessIncarnation(pid, token) is var note
             && (note == besides || _processExited(note) || SessionEndRecord.IsSettled(_paths, source.SessionId, note)))
            : null;

    /// <summary>Posts a terminal session's end once its process has gone and the grace has passed with no SessionEnd hook,
    /// as a watcher's parent monitor does, unless someone else claimed that run's end first. A claim that is never marked
    /// posted is taken over once it is old enough, so the decision waits on one moments old, and on its own after a post
    /// that was lost. The claim and list entry stay until then, so a hook inside the grace finds the source, and a daemon
    /// stopping inside it leaves the decision to the next boot. A session resumed in another process meanwhile is followed
    /// there instead: that process's SessionStart found this claim fresh and started nothing.</summary>
    async Task EndSessionAsync(Tracked tracked) {
        for (var waited = TimeSpan.Zero;;) {
            var step = waited < SessionEndGrace && SessionEndGrace - waited < ProcessCheck ? SessionEndGrace - waited : ProcessCheck;

            try {
                await Task.Delay(step, _time, _closing.Token);
            } catch (OperationCanceledException) {
                return;
            }

            waited += step;

            // A resumed run's own hook got here first and the source follows it already.
            if (!IsCurrent(tracked)) return;

            if (waited < SessionEndGrace) {
                if (LiveClaimant(tracked.Source) is not { } resumed) continue;

                await FollowAsync(tracked, resumed);

                return;
            }

            if (await DecideEndAsync(tracked)) return;
        }
    }

    // False while the end is still owed: another's claim on it is too new to take over, or the last post was lost.
    async Task<bool> DecideEndAsync(Tracked tracked) {
        var source = tracked.Source;

        try {
            using var _ = await _keys.EnterAsync(source.Key, CancellationToken.None);

            if (Volatile.Read(ref _stopping) != 0 || !IsCurrent(tracked)) return true;

            var claimant = LiveClaimant(source);

            switch (SessionEnd.DecideSessionEnd(runsOnElsewhere: claimant is not null, hosted: null, static _ => false)) {
                case SessionEndAction.RunsOnElsewhere:
                    FollowLocked(tracked, claimant!);

                    return true;
                case SessionEndAction.Post when !await PostEndAsync(tracked):
                    return false;
            }

            Forget(tracked);
        } catch (Exception ex) {
            LogFinishFailed(ex, source.Key);
            Forget(tracked);
        }

        return true;
    }

    // False while the end is still owed. A post that reached neither the server nor the spool leaves its claim unmarked, and
    // the next try takes that over once it is old enough. A refused one is decided: sent again, it would be refused again.
    async Task<bool> PostEndAsync(Tracked tracked) {
        var source  = tracked.Source;
        var reason  = SessionEnd.DecideEndReason(parentExited: true, crewFinished: false, wedgedCeiling: false, idle: false, copilotShutdown: false);
        var endedAt = _time.GetUtcNow();

        if (tracked.Disabled || IsDisabled(source) || source.Process is not { } exited
         || !SessionEnd.PostsOwnSessionEnd(reason, source.SubagentId, cursorSuppressesEndPost: false)) {
            LogNoEndPosted(source.Key);

            return true;
        }

        switch (SessionEndRecord.TryClaim(_paths, source.SessionId, exited, endedAt)) {
            case SessionEndTurn.Pending:
                return false;
            case SessionEndTurn.Done:
                LogNoEndPosted(source.Key);

                return true;
        }

        var delivery = await _postSessionEnd(source, SessionEnd.ParentExitEndBody(source.SessionId, source.TranscriptPath, source.Cwd, reason, endedAt, HostedAgent.Terminal));

        if (delivery is SessionEndDelivery.Delivered) SessionEndRecord.MarkPosted(_paths, source.SessionId, exited, _time.GetUtcNow());
        if (delivery is SessionEndDelivery.Rejected) SessionEndRecord.Settle(_paths, source.SessionId, exited, _time.GetUtcNow());
        if (delivery is SessionEndDelivery.Lost) LogEndNotPosted(source.Key);

        return delivery is not SessionEndDelivery.Lost;
    }

    async Task FollowAsync(Tracked ended, ProcessIncarnation resumed) {
        try {
            using var _ = await _keys.EnterAsync(ended.Source.Key, CancellationToken.None);

            FollowLocked(ended, resumed);
        } catch (Exception ex) {
            LogFinishFailed(ex, ended.Source.Key);
        }
    }

    // Under the key's gate, with the ended source's last attempt settled. A fresh source follows the process that resumed
    // the session, under the claim the ended one still holds, as a restore starts one. One whose claim has gone in the
    // meantime is someone else's to record. The exited run owes no end once the session has gone on, whether or not this
    // follow starts, so a stop here leaves the next boot nothing to post for it.
    void FollowLocked(Tracked ended, ProcessIncarnation resumed) {
        var key = ended.Source.Key;

        if (ended.Source.Process is { } exited) SessionEndRecord.Settle(_paths, ended.Source.SessionId, exited, _time.GetUtcNow());

        if (Volatile.Read(ref _stopping) != 0 || !IsCurrent(ended)) return;

        if (ended.Disabled || IsDisabled(ended.Source)) {
            Forget(ended);

            return;
        }

        var source = ended.Source with { Process = resumed, Drained = false };

        if (!_claims.Keeps(key) || !_list.TryAdd(source)) {
            Forget(ended);

            return;
        }

        LogFollowed(key, ended.Source.Process?.Pid ?? 0, resumed.Pid);

        var fresh = _sources[key] = new Tracked(source);
        ended.Settled.TrySetResult();
        Start(fresh);
    }

    bool IsCurrent(Tracked tracked) => _sources.TryGetValue(tracked.Source.Key, out var current) && ReferenceEquals(current, tracked);

    // The transcript's backlog costs the session's first judged tool call otherwise. It never fails a recorder.
    void Warm(RecordedSource source) {
        if (source.SubagentId is not null || source.Vendor != "claude") return;

        var closing = _closing.Token;
        _ = Task.Run(() => ClaudeJudgeWarmup.RunAsync(_config.ConfigRoot, source.SessionId, source.TranscriptPath, source.Cwd, _time, closing));
    }

    async Task FinishQuietlyAsync(string key, CancellationToken ct) {
        try {
            await FinishAsync(key, ct);
        } catch (OperationCanceledException) {
            // The bound passed, and the drain carries on.
        } catch (Exception ex) {
            LogFinishFailed(ex, key);
        }
    }

    // On the source's own loop, so nothing here waits for the source. A failed attempt is retried, and nothing is decided.
    internal void OnAttemptEnded(RecorderAttemptEnded ended) {
        if (!ended.SourceEnded || !_sources.TryGetValue(ended.Source.Key, out var tracked)) return;

        if (ended is { Failure: null, LostClaim: false, LeftLines: false }) tracked.Drained = true;

        if (Volatile.Read(ref _stopping) != 0 && !ended.LostClaim) return;

        tracked.TryEnd(EndedBy.Itself);
        tracked.Ending = true;
        _ = Task.Run(() => Settling is { } settling ? settling(() => SettleAsync(tracked, ended.LostClaim)) : SettleAsync(tracked, ended.LostClaim));
    }

    // The host's finish returns once the key has left, and the gate keeps anyone from adding it back before the claim goes.
    async Task SettleAsync(Tracked tracked, bool lostClaim) {
        var key = tracked.Source.Key;

        try {
            using var gate = await _keys.EnterAsync(key, CancellationToken.None);

            await _host.Value.FinishAsync(key, CancellationToken.None);

            // A stuck source's last moves come long after the disable that stopped it. With no frame behind it, from a kcap
            // that knows none, the marker is all a recorder heard, and what the frame would have cleared is still here.
            if (tracked.Disabled || IsDisabled(tracked.Source)) {
                Silence(tracked.Source.SessionId);
                await ForgetDisabledAsync(tracked.Source, CancellationToken.None);
            }

            tracked.LastAttemptDone.TrySetResult();

            if (lostClaim) {
                _list.Remove(key);
                _sources.TryRemove(key, out var _);
                tracked.Settled.TrySetResult();
            } else if (tracked is { Ended: EndedBy.Process, MayPostEnd: true, Disabled: false, Source.SubagentId: null }) {
                // A stop that landed on the way here leaves the end undecided, as one inside the grace does.
                if (Volatile.Read(ref _stopping) != 0) {
                    if (tracked.Drained) _list.TryAdd(tracked.Source with { Drained = true });
                    tracked.Settled.TrySetResult();
                } else {
                    tracked.EndPending = true;
                    _ = Task.Run(() => EndSessionAsync(tracked));
                }
            } else {
                // Drained behind its agent's exit, it has no line left to answer for, and the session's next process
                // starts its log over. One stopped or moved mid-way keeps its log for whoever records the rest.
                if (tracked is { Drained: true, AgentFinished: true }) _inputLogs.Delete(key);
                Forget(tracked);
            }
        } catch (Exception ex) {
            LogFinishFailed(ex, key);
            tracked.LastAttemptDone.TrySetResult();
            tracked.Settled.TrySetResult();
        }
    }

    void Forget(Tracked tracked) {
        var key = tracked.Source.Key;

        _sources.TryRemove(key, out var _);
        LetGoOfClaim(key);
        _list.Remove(key);
        tracked.Settled.TrySetResult();
    }

    // A claim naming another daemon stays: that daemon took the source and may be recording it. One that can't be read
    // may be this daemon's, and left behind it would hold the source until it went stale.
    void LetGoOfClaim(string key) {
        if (_claims.Keeps(key)) _claims.Release(key);
    }

    /// <summary>A recorder's git and gh run on this process's PATH, which is the user's terminal PATH on a Mac and the
    /// service unit's elsewhere. One that can't start reads as a session with no repository, so it is said here once.</summary>
    static void WarnOfMissingTools(DaemonConfig config, ILogger logger) {
        foreach (var tool in new[] { "git", "gh" })
            if (!config.Binaries.Finds(tool)) LogToolMissing(logger, tool);
    }

    static bool TitlesAllowed(DaemonConfig config, ILogger logger, RecordingSource source) {
        if (config.LocalRoot is not { } root || LocalIntelligenceGate.For(config.ConfigRoot, root).Allows(config.ServerUrl)) return true;

        logger.LogInformation("Not generating a title for {SessionId}: {Reason}", source.SessionId, LocalIntelligenceGate.NotSetUp);

        return false;
    }

    /// <summary>Finishes a title through the CLI beside this binary: a recorder's process path would name the daemon.</summary>
    static void HandOffTitle(DaemonConfig config, ILogger logger, string sessionId, string vendor, string transcriptPath) =>
        StartCli(config, logger, sessionId, TitleGeneration.HandOffCommand, sessionId, vendor, transcriptPath);

    const string GenerateWhatsDone = "generate-whats-done";

    /// <summary>Starts a detached <c>kcap</c> command from the CLI beside this binary, with this daemon's server and config.</summary>
    static void StartCli(DaemonConfig config, ILogger logger, string sessionId, params string[] arguments) {
        try {
            var psi = new ProcessStartInfo(config.KcapCliPath ?? config.CapacitorPath) {
                RedirectStandardOutput = true,
                RedirectStandardInput  = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true,
                Environment = {
                    [ProfileOverrides.UrlVar]    = config.ServerUrl,
                    [ConfigRoot.ConfigDirEnvVar] = config.ConfigRoot.Directory,
                },
            };
            foreach (var argument in arguments) psi.ArgumentList.Add(argument);

            using var process = Process.Start(WindowsLaunchCommand.Apply(psi, config.Binaries));

            if (process is null) {
                LogCliStartFailed(logger, null, arguments[0], sessionId);

                return;
            }

            // It runs to completion by itself, and the pipes must not stay open for its lifetime.
            process.StandardInput.Close();
            process.StandardOutput.Close();
            process.StandardError.Close();
        } catch (Exception ex) {
            LogCliStartFailed(logger, ex, arguments[0], sessionId);
        }
    }

    enum ClaimOutcome { Contended, Taken, HeldByWatcher, Disabled }

    enum EndedBy { None, Hook, Process, Itself }

    sealed class Tracked(RecordedSource source) {
        int _ended;

        public RecordedSource Source { get; set; } = source;

        /// <summary>Who ended this source, taken once: a hook's finish, its process exiting, or the source itself, at a
        /// server stop, an idle end or a lost claim.</summary>
        public EndedBy Ended => (EndedBy)Volatile.Read(ref _ended);

        public bool TryEnd(EndedBy by) => Interlocked.CompareExchange(ref _ended, (int)by, (int)EndedBy.None) == (int)EndedBy.None;

        /// <summary>The end of the process it follows is this daemon's to post if no hook does. False for one a restore
        /// found with no claim of this daemon's left on disk.</summary>
        public bool MayPostEnd { get; set; } = true;

        /// <summary>Its process exited and its end waits out the grace.</summary>
        public bool EndPending { get; set; }

        /// <summary>Its last attempt has ended, the final drain included.</summary>
        public TaskCompletionSource LastAttemptDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The host has it. False from the claim to the agent's start.</summary>
        public bool Running { get; set; }

        /// <summary>The last daemon left it, and no agent of this daemon has taken it.</summary>
        public bool Restored { get; set; }

        /// <summary>Told apart from a source still going, for whoever arrives between its last attempt and the settling.</summary>
        public bool Ending { get; set; }

        /// <summary>Its agent or terminal process has exited and its finish has been asked for.</summary>
        public bool AgentFinished { get; set; }

        /// <summary>A person disabled its session, so it is over, whatever else it says here.</summary>
        public bool Disabled { get; set; }

        /// <summary>Its final drain ended with no failure and nothing left behind.</summary>
        public bool Drained { get; set; }

        public TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Recording {Key}: {Message}")]
    partial void LogRecorder(string key, string message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Tool} is not on this daemon's PATH, so recorded sessions report no repository or pull request through it")]
    static partial void LogToolMissing(ILogger logger, string tool);

    [LoggerMessage(Level = LogLevel.Information, Message = "The transcript of {Key} is at {Path}; moving its recorder there")]
    partial void LogTranscriptMoved(string key, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Taking the claim on {Key} failed")]
    partial void LogClaimFailed(Exception ex, string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} recorded sources are waiting: the server has not said whether it can stop one")]
    partial void LogRestoreUnanswered(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Local history of what the last daemon left could not go on ahead of the server's answer")]
    partial void LogLocalRecoveryFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Local history of {Key} is still stopping, so the source goes on without waiting for it")]
    partial void LogRecoveryStillStopping(string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Picking up what the last daemon left failed once the server answered")]
    partial void LogLateRestoreFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Key} is left for the next boot: the capture scope can't be read, so nothing can say whether it may be imported")]
    partial void LogScopeUnreadable(string key);

    [LoggerMessage(Level = LogLevel.Information, Message = "No claim on {Key} ahead of its launch: something else has its key, and its hook decides")]
    partial void LogClaimGaveUp(string key);

    [LoggerMessage(Level = LogLevel.Information, Message = "Not picking up {Key}: {Outcome}")]
    partial void LogNotRestored(string key, ClaimOutcome outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Not recording {Key}: its session was disabled")]
    partial void LogDisabled(string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Key} may have lines the server never got, and is marked for import")]
    partial void LogMarkedForImport(string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Marking {Key} for import failed")]
    partial void LogMarkFailed(Exception ex, string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Recording {Key} could not start")]
    partial void LogStartFailed(Exception ex, string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Finishing the recording of {Key} failed")]
    partial void LogFinishFailed(Exception ex, string key);

    [LoggerMessage(Level = LogLevel.Information, Message = "The terminal process {Pid} of {Key} has exited; finishing its recording")]
    partial void LogProcessExited(string key, int pid);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Looking for terminal processes that have exited failed")]
    partial void LogProcessCheckFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "The terminal process {Pid} of {Key} has exited and the session runs on in {Claimant}; following that")]
    partial void LogFollowed(string key, int pid, int claimant);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The recorded sources could not take {Key} as it follows the session; letting it go for the session's hooks to take")]
    partial void LogFollowUnlisted(string key);

    [LoggerMessage(Level = LogLevel.Information, Message = "No session end posted for {Key}: a hook posts it, the session was disabled, or it runs on elsewhere")]
    partial void LogNoEndPosted(string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The session end of {Key} was neither posted nor spooled; trying again")]
    partial void LogEndNotPosted(string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Starting the CLI's {Command} for {SessionId} failed")]
    static partial void LogCliStartFailed(ILogger logger, Exception? ex, string command, string sessionId);
}
