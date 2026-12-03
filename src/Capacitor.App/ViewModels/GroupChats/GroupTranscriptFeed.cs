using System.Globalization;
using Capacitor.App.Services;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.ContextLog;

namespace Capacitor.App.ViewModels.GroupChats;

/// A group's chat: every linked session's windowed feed merged with the group's entries by <see cref="GroupTimeline"/>.
/// A session with older lines left has loaded only back to its oldest line's time, so the merge is complete only above
/// the floor, the latest such time; lines below it are held until older pages bring the floor down. Reads and rebuilds
/// run under one lock and never wait: entry reads run on the source's own task and signal Changed when done.
internal sealed class GroupTranscriptFeed : IPagedTranscriptFeed {
    /// Each sub-feed seeds its latest window, never the whole session.
    public const int SessionWindow = RemoteTranscriptFeed.Window;
    /// How long a run held for the entries read after its prompt waits before it is delivered anyway.
    public static readonly TimeSpan EntryWait = TimeSpan.FromSeconds(5);
    /// Each read rebuilds the whole merged timeline, so a session's streamed lines wake the chat at most this often.
    public static readonly TimeSpan RebuildInterval = TimeSpan.FromMilliseconds(100);

    readonly IGroupChatFeedSource _group;
    readonly Func<string, IPagedTranscriptFeed> _openSession;
    readonly Func<string, string> _agentLabel;
    readonly TimeProvider _time;
    readonly Action<string> _log;
    readonly Lock _lock = new();
    readonly Dictionary<string, IPagedTranscriptFeed> _feeds = new(StringComparer.Ordinal);
    /// Every line each session's feed has loaded, in stream order.
    readonly Dictionary<string, List<ProjectedLine>> _lines = new(StringComparer.Ordinal);
    /// Sessions whose first window is in; a refused session counts as an empty one.
    readonly HashSet<string> _seeded = new(StringComparer.Ordinal);
    readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    /// Native prompts whose runs wait for the entries read that follows them.
    readonly List<(int Seq, string SessionId, long Offset, ITimer Timer)> _holds = [];
    readonly CancellationTokenSource _lifetime = new();
    readonly IDisposable _stateSubscription;
    readonly IDisposable? _capabilitySubscription;
    IReadOnlyDictionary<string, string[]>? _capabilities;
    readonly ITimer _wake;
    bool _wakeArmed;
    DateTimeOffset? _lastRead;
    GroupChatState? _state;
    bool _entriesRead;
    bool _refreshing;
    bool _refreshWanted;
    int _holdSeq;
    bool _dirty;
    bool _disposed;
    /// Keys handed to the chat, in the order it shows them; null until the first Reset.
    List<string>? _delivered;
    long _firstOffset;
    long _lastOffset;

    /// <param name="openSession">Opens a windowed sub-feed (<see cref="OpenSession"/>) and holds its access lease until disposed.</param>
    /// <param name="agentLabel">A vendor token's display name.</param>
    /// <param name="vendorCapabilities">The pinned daemon's capabilities per vendor; a guest's answer reads as read-only only
    /// where its vendor advertises that it enforces it.</param>
    public GroupTranscriptFeed(IGroupChatFeedSource group, Func<string, IPagedTranscriptFeed> openSession,
            Func<string, string> agentLabel, TimeProvider time, Action<string> log,
            IObservable<IReadOnlyDictionary<string, string[]>?>? vendorCapabilities = null) {
        _group = group;
        _openSession = openSession;
        _agentLabel = agentLabel;
        _time = time;
        _log = log;
        _wake = time.CreateTimer(_ => OnWakeElapsed(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _stateSubscription = group.State.Subscribe(OnState);
        _capabilitySubscription = vendorCapabilities?.Subscribe(capabilities => {
            lock (_lock) _capabilities = capabilities;
        });
    }

    /// A session's feed as a group reads it: its latest window, without injected history, under its own access lease.
    public static IPagedTranscriptFeed OpenSession(string sessionId, string vendor, SessionAccessService access, SessionEventsReader readEvents,
            IServerLane lane, TimeProvider time, Action<string> log) {
        var lease = access.Acquire(sessionId);
        return new LeasedTranscriptFeed(
            new RemoteTranscriptFeed(sessionId, vendor, lease.State, readEvents, lane, time, log, window: SessionWindow, skipInjectedHistory: true),
            lease);
    }

    public event Action? Changed;

    /// False while a session's lines wait out the rebuild interval; its end wakes the chat.
    public bool HasPendingChanges {
        get {
            lock (_lock) {
                if (!_dirty && !_feeds.Values.Any(f => f.HasPendingChanges)) return false;
            }
            return !Throttled();
        }
    }

    /// While any session has older lines, which also means lines are held below the floor.
    public bool HasOlder {
        get { lock (_lock) return _feeds.Values.Any(f => f.HasOlder); }
    }

    public bool HasUndrainedOlder {
        get { lock (_lock) return _feeds.Values.Any(f => f.HasUndrainedOlder); }
    }

    public bool PrefetchesOlder => false;

    /// Paging every linked session back to its start grows each rebuild toward the whole history, so only a scroll pages.
    public bool PagesBackWhileLive => false;

    public bool ReadsOffUiThread => true;

    public long? CurrentOffset {
        get { lock (_lock) return _delivered is null ? null : _lastOffset + 1; }
    }

    /// Pages the sessions whose oldest loaded line defines the floor, and any whose loaded lines carry no time to set one.
    public bool RequestOlder() {
        List<IPagedTranscriptFeed> floor;
        lock (_lock) {
            if (_disposed) return false;
            var at = Floor();
            floor = [.. _feeds.Where(f => f.Value.HasOlder && OldestAt(f.Key) is var oldest && (oldest is null || oldest == at)).Select(f => f.Value)];
        }
        var asked = false;
        foreach (var feed in floor) asked |= feed.RequestOlder();
        return asked;
    }

    public FeedRead ReadAppended() {
        var read = ReadLocked();
        Refresh();
        return read;
    }

    FeedRead ReadLocked() {
        lock (_lock) {
            _dirty = false;
            _lastRead = _time.GetUtcNow();
            if (_disposed || _state is not { } state) return Empty;
            foreach (var (sessionId, feed) in _feeds) Drain(sessionId, feed, state);
            if (!_entriesRead || _feeds.Keys.Any(id => !_seeded.Contains(id))) return Empty;

            var visible = Visible(state);
            var cut = Cut(visible);
            if (_delivered is null) return Reset(visible, cut);

            var start = IndexOfRun(visible);
            if (start < 0) return Reset(visible, cut, [.. _delivered]);
            var end = start + _delivered.Count;
            cut = Math.Max(cut, end);

            var older = new List<ProjectedLine>(start);
            var next = _firstOffset;
            for (var i = start - 1; i >= 0; i--) {
                var (key, line, at) = visible[i];
                // An opening line keeps its event number, which sits below every timed offset.
                next = IsOpening(key, line) ? line.Offset : GroupFeedOffsets.Before(next, at);
                older.Insert(0, line with { Offset = next });
            }
            var lines = new List<ProjectedLine>(cut - end);
            for (var i = end; i < cut; i++) {
                var line = visible[i].Line;
                _lastOffset = Math.Max(line.Offset, _lastOffset + 1);
                lines.Add(line with { Offset = _lastOffset });
            }
            if (older.Count > 0) _firstOffset = older[0].Offset;
            _delivered.InsertRange(0, visible.Take(start).Select(v => v.Key));
            _delivered.AddRange(visible.Skip(end).Take(cut - end).Select(v => v.Key));
            return new(FeedStatus.Ok, lines) { Older = older };
        }
    }

    static FeedRead Empty => new(FeedStatus.Ok, []);

    /// <param name="shown">Keys the chat showed before this reset: the snapshot ends at the first line it did not, so a
    /// send's echo that arrives with a reset can still settle that send.</param>
    FeedRead Reset(List<(string Key, ProjectedLine Line, DateTimeOffset At)> visible, int cut, HashSet<string>? shown = null) {
        var lines = visible.Take(cut).ToList();
        _delivered = [.. lines.Select(v => v.Key)];
        var offset = long.MinValue;
        long? fresh = null;
        var delivered = new List<ProjectedLine>(lines.Count);
        foreach (var (key, line, _) in lines) {
            offset = Math.Max(line.Offset, offset == long.MinValue ? line.Offset : offset + 1);
            delivered.Add(line with { Offset = offset });
            if (fresh is null && shown?.Contains(key) == false) fresh = offset;
        }
        _firstOffset = delivered.Count > 0 ? delivered[0].Offset : GroupFeedOffsets.After(long.MinValue, _time.GetUtcNow());
        _lastOffset = delivered.Count > 0 ? delivered[^1].Offset : _firstOffset - 1;
        return new(FeedStatus.Reset, delivered, fresh ?? _lastOffset + 1);
    }

    /// Where the delivered keys sit, as one contiguous run, in the rebuilt list; -1 when they no longer do.
    int IndexOfRun(List<(string Key, ProjectedLine Line, DateTimeOffset At)> visible) {
        var delivered = _delivered!;
        if (delivered.Count == 0) return 0;
        var start = visible.FindIndex(v => v.Key == delivered[0]);
        if (start < 0 || start + delivered.Count > visible.Count) return -1;
        for (var i = 1; i < delivered.Count; i++)
            if (visible[start + i].Key != delivered[i]) return -1;
        return start;
    }

    void Drain(string sessionId, IPagedTranscriptFeed feed, GroupChatState state) {
        var read = feed.ReadAppended();
        var lines = _lines[sessionId];
        switch (read.Status) {
            case FeedStatus.Reset:
                lines.Clear();
                lines.AddRange(read.Lines);
                _seeded.Add(sessionId);
                _reported.Remove(sessionId);
                break;
            case FeedStatus.Missing or FeedStatus.Failed:
                _seeded.Add(sessionId);
                if (_reported.Add(sessionId)) _log($"group chat: session \"{sessionId}\" unavailable: {read.Failure ?? read.Status.ToString()}");
                break;
            default:
                lines.InsertRange(0, read.Older);
                lines.AddRange(read.Lines);
                if (_seeded.Contains(sessionId)) foreach (var line in read.Lines) HoldIfPrompt(sessionId, line, state);
                break;
        }
    }

    /// The server records a message before dispatching it, so the entries read after a native prompt holds that
    /// prompt's entry, which sorts ahead of its run; delivering the run first would end every turn in a Reset.
    void HoldIfPrompt(string sessionId, ProjectedLine line, GroupChatState state) {
        if (!line.Projection.Envelopes.Any(e => e.Kind == AcpEventKind.UserMessage)) return;
        if (sessionId == state.Detail.HostSessionId && line.Offset <= (state.Detail.HostCutoffEventNumber ?? -1)) return;
        var seq = ++_holdSeq;
        _holds.Add((seq, sessionId, line.Offset, _time.CreateTimer(_ => Release(h => h == seq), null, EntryWait, Timeout.InfiniteTimeSpan)));
        _refreshWanted = true;
    }

    /// Starts an entries read when one is wanted and none is out; called outside the lock.
    void Refresh() {
        int upTo;
        CancellationToken token;
        lock (_lock) {
            if (_disposed || _refreshing || !_refreshWanted) return;
            _refreshing = true;
            _refreshWanted = false;
            upTo = _holdSeq;
            token = _lifetime.Token;
        }
        Task read;
        try { read = _group.RefreshEntriesAsync(token); }
        catch (Exception ex) { read = Task.FromException(ex); }
        read.ContinueWith(done => Refreshed(done, upTo), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    void Refreshed(Task read, int upTo) {
        if (read.Exception is { } failure) _log($"group chat: entries: {failure.GetBaseException().Message}");
        lock (_lock) {
            if (_disposed) return;
            _refreshing = false;
            _entriesRead = true;
            // A prompt held while this read was out needs a read that starts after it.
            if (_holds.Any(h => h.Seq > upTo)) _refreshWanted = true;
        }
        Release(seq => seq <= upTo);
        Refresh();
    }

    void Release(Func<int, bool> which) {
        lock (_lock) {
            if (_disposed) return;
            foreach (var hold in _holds.Where(h => which(h.Seq)).ToList()) {
                hold.Timer.Dispose();
                _holds.Remove(hold);
            }
            _dirty = true;
        }
        Changed?.Invoke();
    }

    /// Delivery stops at the first line of a held prompt's run, or its author header or late-answer note.
    int Cut(List<(string Key, ProjectedLine Line, DateTimeOffset At)> visible) {
        if (_holds.Count == 0) return visible.Count;
        for (var i = 0; i < visible.Count; i++) {
            if (Owner(visible[i].Key) is not var (sessionId, offset)) continue;
            if (_holds.Any(h => h.SessionId == sessionId && offset >= h.Offset)) return i;
        }
        return visible.Count;
    }

    /// The session and offset a timeline key names: "{session}:{offset}", or that prefixed by "late:" or "author:".
    static (string SessionId, long Offset)? Owner(string key) {
        if (key.StartsWith("entry:", StringComparison.Ordinal)) return null;
        var body = IsRunNote(key) ? key[(key.IndexOf(':') + 1)..] : key;
        var colon = body.LastIndexOf(':');
        return colon > 0 && long.TryParse(body.AsSpan(colon + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var offset)
            ? (body[..colon], offset) : null;
    }

    static bool IsOpening(string key, ProjectedLine line) =>
        !IsRunNote(key) && Owner(key) is var (_, offset) && offset == line.Offset;

    static bool IsRunNote(string key) =>
        key.StartsWith("late:", StringComparison.Ordinal) || key.StartsWith("author:", StringComparison.Ordinal);

    /// The timeline at or above the floor, each line with its time.
    List<(string Key, ProjectedLine Line, DateTimeOffset At)> Visible(GroupChatState state) {
        var input = new GroupTimelineInput(state.Detail, state.Entries,
            _lines.ToDictionary(s => s.Key, s => (IReadOnlyList<ProjectedLine>)[.. s.Value], StringComparer.Ordinal));
        var floor = Floor();
        var visible = new List<(string, ProjectedLine, DateTimeOffset)>();
        DateTimeOffset? previous = null;
        var shown = _delivered is null ? null : new HashSet<string>(_delivered, StringComparer.Ordinal);
        var capabilities = _capabilities;
        foreach (var line in GroupTimeline.Build(input, _agentLabel, shown,
                     vendor => capabilities?.GetValueOrDefault(vendor)?.Contains(HostedVendorCapabilities.AskReadOnly) == true)) {
            var at = TimeOf(line.Line) ?? previous ?? state.Detail.CreatedAt;
            previous = at;
            if (floor is null || at >= floor) visible.Add((line.Key, line.Line, at));
        }
        return visible;
    }

    /// The latest oldest-loaded time over sessions that still have older lines; null when none has.
    DateTimeOffset? Floor() {
        DateTimeOffset? floor = null;
        foreach (var (sessionId, feed) in _feeds) {
            if (!feed.HasOlder || OldestAt(sessionId) is not { } at) continue;
            if (floor is null || at > floor) floor = at;
        }
        return floor;
    }

    DateTimeOffset? OldestAt(string sessionId) => _lines[sessionId].Select(TimeOf).FirstOrDefault(at => at is not null);

    static DateTimeOffset? TimeOf(ProjectedLine line) =>
        line.Projection.Envelopes is [{ TimestampIso: { } iso }, ..]
        && DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    void OnState(GroupChatState? state) {
        List<string> missing;
        lock (_lock) {
            if (_disposed) return;
            if (_state is null && state is not null) _refreshWanted = true;
            _state = state;
            _dirty = true;
            missing = state is null ? [] : [.. Linked(state).Distinct(StringComparer.Ordinal).Where(id => !_feeds.ContainsKey(id))];
        }
        foreach (var sessionId in missing) {
            var feed = _openSession(sessionId);
            lock (_lock) {
                if (_disposed || _feeds.ContainsKey(sessionId)) {
                    feed.Dispose();
                    continue;
                }
                _feeds[sessionId] = feed;
                _lines[sessionId] = [];
            }
            feed.Changed += OnSessionChanged;
        }
        Refresh();
        Changed?.Invoke();
    }

    void OnSessionChanged() {
        if (!Throttled()) Changed?.Invoke();
    }

    /// Within the rebuild interval of the last read: arms the wake for its end.
    bool Throttled() {
        lock (_lock) {
            if (_disposed || _wakeArmed) return true;
            if (_lastRead is not { } last) return false;
            var due = last + RebuildInterval - _time.GetUtcNow();
            if (due <= TimeSpan.Zero) return false;
            _wakeArmed = true;
            _wake.Change(due, Timeout.InfiniteTimeSpan);
            return true;
        }
    }

    void OnWakeElapsed() {
        lock (_lock) {
            if (_disposed) return;
            _wakeArmed = false;
        }
        Changed?.Invoke();
    }

    static IEnumerable<string> Linked(GroupChatState state) {
        if (state.Detail.HostSessionId is { } host) yield return host;
        foreach (var participant in state.Detail.Participants) {
            if (!participant.IsHost && participant.SessionId is { } session) yield return session;
            foreach (var earlier in participant.EarlierSessionIds) yield return earlier;
        }
    }

    public void Dispose() {
        List<IPagedTranscriptFeed> feeds;
        lock (_lock) {
            if (_disposed) return;
            _disposed = true;
            feeds = [.. _feeds.Values];
            _feeds.Clear();
            foreach (var hold in _holds) hold.Timer.Dispose();
            _holds.Clear();
        }
        _wake.Dispose();
        _stateSubscription.Dispose();
        _capabilitySubscription?.Dispose();
        _lifetime.Cancel();
        _lifetime.Dispose();
        foreach (var feed in feeds) {
            feed.Changed -= OnSessionChanged;
            feed.Dispose();
        }
    }
}
