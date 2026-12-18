using System.Globalization;
using System.Text.Json;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Recording.Harness.MistralVibe;

namespace Capacitor.Cli.Harness.MistralVibe;

/// <summary>
/// Stores the subagents of one Vibe session a daemon hosts. The session itself is stored from its ACP stream, which
/// says a subagent was spawned and nothing of what it does, so each one's own store is followed by the watcher a
/// terminal session's subagent gets.
/// </summary>
sealed class MistralVibeSubagentFollower(
        ConfigRoot config, ProfileContext profiles, ICapacitorHttpClient http, WatcherManager watchers, TimeProvider time,
        string sessionDir, string? model, Action<string> log) {
    static readonly TimeSpan NamesGap = TimeSpan.FromSeconds(2);

    /// <summary>How often a subagent at work is checked for a live watcher, since starting one can fail silently.</summary>
    static readonly TimeSpan WatcherCheckGap = TimeSpan.FromSeconds(5);

    /// <summary>How long an idle subagent's store stays unchanged before it counts as finished.</summary>
    static readonly TimeSpan IdleFor = TimeSpan.FromSeconds(30);

    /// <summary>How long one finish may take, so a server that does not answer cannot hold the others up.</summary>
    static readonly TimeSpan FinishCap = TimeSpan.FromSeconds(8);

    readonly string                    _sessionId = SessionIds.Canonical(Path.GetFileName(sessionDir))!;
    readonly string                    _storeRoot = Path.GetDirectoryName(sessionDir)!;
    readonly MistralVibeSubagentFinder _finder    = new(time, log);
    readonly Dictionary<string, Child> _children  = new(StringComparer.Ordinal);

    (long Size, long Ticks) _namesReadAt;
    DateTimeOffset          _nextNames = DateTimeOffset.MinValue;
    string?                 _readProblem;

    sealed class Child(MistralVibeSubagent subagent, string agentId, string dir, string copy, string key) {
        public MistralVibeSubagent      Subagent   { get; set; } = subagent;
        public string                   AgentId    => agentId;
        public string                   Dir        => dir;
        public string                   Copy       => copy;
        public string                   Key        => key;
        public string                   AgentType  => Subagent.AgentType ?? "subagent";
        public bool                     Registered { get; set; }
        public (long Size, long Ticks)? Seen       { get; set; }
        public DateTimeOffset           QuietSince { get; set; }
        public DateTimeOffset           NextWatcherCheck { get; set; }
        public string?                  Problem    { get; set; }

        /// <summary>The store as it was when its subagent finished, kept so a later run knows it is stored already.</summary>
        public string FinishedFile => copy + ".finished";
    }

    /// <summary>One look at the session's subagents: starts what is new, finishes what went idle.</summary>
    public async Task TickAsync(CancellationToken ct) {
        if (DisabledSessions.IsDisabledByPerson(_sessionId, config)) return;

        foreach (var child in Found(readNames: time.GetUtcNow() >= _nextNames)) {
            ct.ThrowIfCancellationRequested();
            await GuardedAsync(child, () => FollowAsync(child, ct));
        }
    }

    /// <summary>Finishes every subagent not finished yet, one the session's end came too soon for included.</summary>
    public async Task FinishAllAsync() {
        if (DisabledSessions.IsDisabledByPerson(_sessionId, config)) return;

        Child[] children = [.. Found(readNames: true)
            .Concat(MistralVibeSubagentFinder.BySession(_storeRoot)[Path.GetFileName(sessionDir)].Select(Track).OfType<Child>()).Distinct()];
        await Task.WhenAll(children.Where(c => !IsFinished(c, Signature(c))).Select(c => GuardedAsync(c, async () => {
            if (!await TimeBudget.RunCappedAsync(() => FinishAsync(c, CancellationToken.None), FinishCap, time))
                throw new TimeoutException("the server took too long");
        })));
    }

    Child[] Found(bool readNames) {
        try {
            if (readNames) {
                ReadNames();
                _readProblem = null;
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // The subagents' own stores still say whose they are.
            if (_readProblem != ex.Message) log($"Mistral Vibe session {_sessionId} cannot be read yet: {ex.Message}");
            _readProblem = ex.Message;
        }

        return [.. _finder.Ready(sessionDir).Select(Track).OfType<Child>()];
    }

    void ReadNames() {
        _nextNames = time.GetUtcNow() + NamesGap;

        var signature = MistralVibeLiveTranscript.StoreSignature(sessionDir);
        if (signature == _namesReadAt) return;

        _finder.Name(MistralVibeUnifiedStore.Read(sessionDir).Subagents);
        _namesReadAt = signature;
    }

    Child? Track(MistralVibeSubagent subagent) {
        if (subagent.AgentId is not { } agentId) return null;

        if (_children.TryGetValue(agentId, out var known)) {
            if (known.Subagent.AgentType is null) known.Subagent = subagent;

            return known;
        }

        var key = $"{_sessionId}-{agentId}";

        return _children[agentId] = new(subagent, agentId, Path.Combine(_storeRoot, subagent.ChildSessionId), MistralVibeLiveTranscript.PathFor(config, key), key);
    }

    async Task FollowAsync(Child child, CancellationToken ct) {
        var signature = Signature(child);
        if (IsFinished(child, signature)) return;

        if (!child.Registered) await RegisterAsync(child, ct);

        if (child.Seen != signature) {
            child.Seen       = signature;
            child.QuietSince = time.GetUtcNow();
        } else if (time.GetUtcNow() - child.QuietSince >= IdleFor && IsIdle(child)) {
            // A finish that fails waits as long again before the next.
            child.QuietSince = time.GetUtcNow();
            await FinishAsync(child, ct);

            return;
        }

        if (time.GetUtcNow() < child.NextWatcherCheck) return;
        child.NextWatcherCheck = time.GetUtcNow() + WatcherCheckGap;

        // No agent process is above this one, and the one found past the daemon outlives both.
        await watchers.EnsureWatcherRunning(child.Key, child.Copy, child.AgentId, sessionIdOverride: _sessionId, vendor: "mistral-vibe", parentPid: Environment.ProcessId);
    }

    async Task RegisterAsync(Child child, CancellationToken ct) {
        MistralVibeLiveTranscript.Follow(child.Dir, child.Copy, model);

        using var client = await http.ForBackgroundAsync(ct);
        var       server = new RoutedImportClient(client, time, profiles.Resolution.ServerUrl!);

        // The server forgets across a restart that it recorded a start, and would record a second run of the subagent.
        var known = await server.FetchServerWatermarkAsync(_sessionId, ct, child.AgentId) is not null;
        ThrowIfDisabled();

        if (!known
         && !await server.PostSyntheticHookAsync("subagent-start", SubagentHookPayloads.Start(_sessionId, child.AgentId, child.AgentType, child.Copy), ct))
            throw new HttpRequestException("the server did not accept its start");

        child.Registered = true;
        log($"Mistral Vibe subagent {child.AgentId} ({child.AgentType}) is being stored");
    }

    async Task FinishAsync(Child child, CancellationToken ct) {
        // Yield first, so a caller's time cap is running before a long store is read.
        await Task.Yield();

        // Read before the copy, so anything the store gains from here on counts as new work.
        var signature = Signature(child);
        if (!child.Registered) await RegisterAsync(child, ct);

        await watchers.KillWatcher(child.Key);
        var copied  = MistralVibeLiveTranscript.Sync(child.Dir, child.Copy, model) is { Partial: false };
        var drained = await watchers.InlineDrainAsync(_sessionId, child.Copy, child.AgentId, vendor: "mistral-vibe");

        ThrowIfDisabled();
        var status = await SubagentLifecycleHooks.PostStopAsync(profiles, http, time, _sessionId, child.AgentId, child.AgentType, child.Copy);
        if (status is < 200 or >= 300 && HookSpool.IsRetryable(status)) throw new HttpRequestException($"the server answered its end with {status}");

        // After the stop, so trouble with one line does not leave the subagent looking busy.
        if (!copied || !drained) throw new IOException("its last lines could not be sent");

        File.WriteAllText(child.FinishedFile, Text(signature));
        log($"Mistral Vibe subagent {child.AgentId} is finished");
    }

    /// <summary>Asked again before each post, since disabling also deletes what the server holds and a later post would put
    /// part of it back.</summary>
    void ThrowIfDisabled() {
        if (DisabledSessions.IsDisabledByPerson(_sessionId, config)) throw new IOException("storing this session was turned off");
    }

    /// <summary>One subagent's trouble must not keep the others from being stored, and is said once while it lasts.</summary>
    async Task GuardedAsync(Child child, Func<Task> work) {
        try {
            await work();
            child.Problem = null;
        } catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or TimeoutException or SessionDeletedException or JsonException) {
            if (child.Problem == ex.Message) return;
            child.Problem = ex.Message;
            log($"Mistral Vibe subagent {child.AgentId} is not fully stored yet: {ex.Message}");
        }
    }

    static (long Size, long Ticks) Signature(Child child) => MistralVibeLiveTranscript.StoreSignature(child.Dir);

    static string Text((long Size, long Ticks) signature) => string.Create(CultureInfo.InvariantCulture, $"{signature.Size} {signature.Ticks}");

    static bool IsFinished(Child child, (long Size, long Ticks) signature) {
        try {
            return File.Exists(child.FinishedFile) && File.ReadAllText(child.FinishedFile) == Text(signature);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    static bool IsIdle(Child child) {
        try {
            using var summary = JsonDocument.Parse(File.ReadAllTextShared(Path.Combine(child.Dir, "listing-summary.json")));

            return summary.RootElement.Obj("entry")?.Obj("session")?.Obj("status")?.Str("type") == "idle";
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
            return false;
        }
    }
}
