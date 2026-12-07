using System.Reactive.Disposables;
using System.Text.Json;
using Capacitor.App.Services;
using Capacitor.Cli.Core;
using Capacitor.Models.Transcripts.UserMessages;

namespace Capacitor.App.ViewModels;

/// A subagent's own events on another machine, paged from the server. The hub tails only a session's
/// root stream, so a running subagent is polled at a slower pace than the chat reads, and an ended one
/// more slowly still.
internal sealed class RemoteSubagentFeed(
        string sessionId, string agentId, string vendor, SubagentEventsReader read, Func<bool> running,
        TimeProvider time, Action<string> log, IObservable<SessionAccessState>? access = null,
        Func<bool>? isCurrentSession = null, Func<int>? account = null) : IChatTranscriptFeed {
    readonly Lock _copyLock = new();
    /// The signed-in account the loaded rows were admitted under; another account cannot copy or navigate them.
    int? _admittedAccount;
    /// Set until a read from the start under the current account replaces rows another account loaded.
    bool _replay;
    readonly SingleAssignmentDisposable _accessSubscription = new();
    int _observingAccess;
    int _copyRevision;
    bool _parentDenied;
    /// The server refused this subagent to the reader, as opposed to a read that failed.
    bool _refused;
    bool _copyAllowed;

    internal bool ReadingAccessRevoked { get { lock (_copyLock) return _parentDenied || _refused || !(isCurrentSession?.Invoke() ?? true); } }

    internal bool CanCopy(int revision) {
        lock (_copyLock)
            return _copyAllowed && revision == _copyRevision && (isCurrentSession?.Invoke() ?? true)
                && _admittedAccount == account?.Invoke();
    }

    void ObserveAccess() {
        if (access is null || Interlocked.Exchange(ref _observingAccess, 1) != 0) return;
        _accessSubscription.Disposable = access.Subscribe(state => {
            lock (_copyLock) {
                _parentDenied = state == SessionAccessState.Denied
                    || _parentDenied && state != SessionAccessState.Established;
                if (_parentDenied) DenyCopyLocked();
            }
        });
    }

    void DenyCopy() {
        lock (_copyLock) DenyCopyLocked();
    }

    void DenyCopyLocked() {
        _copyAllowed = false;
        _copyRevision++;
    }

    int? AdmitCopy(int revision, int? readAs) {
        lock (_copyLock) {
            if (_accessSubscription.IsDisposed || _parentDenied || revision != _copyRevision) return null;
            _refused = false;
            _copyAllowed = true;
            _admittedAccount = readAs;
            return revision;
        }
    }
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    /// Once its subagent has ended the feed still looks now and then: nothing bounds how long its last
    /// events can trail the parent's word that it ended.
    internal static readonly TimeSpan EndedPollInterval = TimeSpan.FromSeconds(30);
    const int MaxPagesPerRead = 20;

    readonly IChatDisplayRules? _rules = TranscriptChat.SubagentRulesFor(vendor);
    ScheduledPrompts _scheduled = new();
    readonly CancellationTokenSource _lifetime = new();
    /// The server's `from` counts the events already received, not an event number: a stream whose oldest
    /// events have aged out starts above zero.
    long _next;
    long _lastEvent = -1;
    long? _position;
    string? _loggedFailure;
    DateTimeOffset? _fetchedAt;
    /// Reads made since the subagent was last seen running. Its last events can reach the server after
    /// the parent hears it ended, so one more read follows before the feed stops.
    int _readsSinceEnded;
    bool _complete;
    /// A refusal stands until the next fetch: the chat clears it on any other read, so a poll the
    /// interval skips repeats it.
    FeedRead _standing = new(FeedStatus.Ok, []);

    public long? CurrentOffset => _position;

    public FeedRead ReadAppended() {
        CancellationToken token;
        try { token = _lifetime.Token; } catch (ObjectDisposedException) { return new(FeedStatus.Ok, []); }
        if (token.IsCancellationRequested) return new(FeedStatus.Ok, []);
        ObserveAccess();
        var now = time.GetUtcNow();
        if (_fetchedAt is { } last && now - last < (_complete ? EndedPollInterval : PollInterval)) return _standing;
        _fetchedAt = now;
        var read = Fetch(token);
        _standing = read.Status is FeedStatus.Missing or FeedStatus.Failed ? read : new(FeedStatus.Ok, []);
        return read;
    }

    FeedRead Fetch(CancellationToken token) {
        // Read before fetching: a subagent that ended before this fetch began is complete once it lands.
        var ended = !running();
        // Taken with the revision: an account change during the fetch leaves its page under the account it began with.
        var readAs = account?.Invoke();
        int revision;
        lock (_copyLock) {
            // Rows another account loaded are not this one's to copy, so the stream is read again from the start
            // and replaces them.
            if (!_replay && _admittedAccount is { } loadedAs && loadedAs != readAs && _lastEvent >= 0) {
                _replay = true;
                _readsSinceEnded = 0;
                _complete = false;
                DenyCopyLocked();
            }
            revision = _copyRevision;
        }
        if (_replay) Rewind();
        var status = _replay ? FeedStatus.Reset : FeedStatus.Ok;
        int? admitted = null;
        var lines = new List<ProjectedLine>();
        try {
            for (var page = 0; page < MaxPagesPerRead; page++) {
                var fetch = read(sessionId, agentId, _next, token).GetAwaiter().GetResult();
                // The server admits the route once its subagent row projects, which can trail the start record.
                if (fetch.NotFound) {
                    DenyCopy();
                    // An ended subagent the server still cannot find counts toward completion, so its polls slow down.
                    if (ended) Settle(ended);
                    if (_replay) return new(FeedStatus.Ok, []);
                    KeepUnadmitted(lines, admitted: null);
                    return new(lines.Count > 0 || !ended ? FeedStatus.Ok : FeedStatus.Missing, lines);
                }
                if (fetch.Unauthorized) {
                    lock (_copyLock) {
                        _refused = true;
                        DenyCopyLocked();
                    }
                    if (_replay) lines.Clear();
                    KeepUnadmitted(lines, admitted: null);
                    return Failed(lines, "not authorized to read this subagent");
                }
                if (fetch.Page is not { } dto) {
                    if (fetch.Failure is { } why && why != _loggedFailure) log($"subagent read: {why}");
                    _loggedFailure = fetch.Failure;
                    if (_replay) lines.Clear();
                    KeepUnadmitted(lines, admitted);
                    return Failed(lines, fetch.Failure is null ? "could not reach the server" : "could not read this subagent", admitted);
                }
                admitted = AdmitCopy(revision, readAs);
                _loggedFailure = null;
                var from = _next;
                var received = 0;
                foreach (var evt in dto.Events ?? []) {
                    received++;
                    if (evt.EventNumber <= _lastEvent) continue;
                    _lastEvent = evt.EventNumber;
                    _position  = evt.EventNumber;
                    if (evt.Body is { } body && Project(evt.EventType, body.GetRawText(), evt.Vendors, evt.EventNumber, evt.Timestamp) is { } line)
                        lines.Add(line);
                }
                if (dto.NextFrom is not { } nextFrom) {
                    _next = from + received;
                    Settle(ended);
                    break;
                }
                _next = Math.Max(from + received, nextFrom);
            }
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            return new(FeedStatus.Ok, []);
        } catch (Exception ex) {
            log($"subagent read: {ex.Message}");
            if (_replay) lines.Clear();
            KeepUnadmitted(lines, admitted);
            return Failed(lines, "could not read this subagent", admitted);
        }
        // Only an admitted page ends a replay; rows shown without one are replaced by the next read that is.
        _replay = admitted is null && (_replay || lines.Count > 0);
        return new(status, lines) { CopyRevision = admitted };
    }

    // Rows that reach the chat without an admitted grant must not become copyable under a later one.
    void KeepUnadmitted(List<ProjectedLine> lines, int? admitted) {
        if (lines.Count > 0 && admitted is null) _replay = true;
    }

    // A replay that stops short starts over, so the rows it replaces are never followed by part of the stream.
    void Rewind() {
        _next = 0;
        _lastEvent = -1;
        _position = null;
        _scheduled = new();
    }

    void Settle(bool ended) {
        _readsSinceEnded = ended ? _readsSinceEnded + 1 : 0;
        _complete = _readsSinceEnded > 1;
    }

    // A failure past a page already read keeps that page: the chat drops a failed read's lines, and the
    // next poll resumes after them. A transient failure keeps the grant that admitted them; a refusal passes none.
    static FeedRead Failed(List<ProjectedLine> lines, string failure, int? admitted = null) =>
        lines.Count > 0 ? new(FeedStatus.Ok, lines) { CopyRevision = admitted } : new(FeedStatus.Failed, lines, Failure: failure);

    ProjectedLine? Project(string eventType, string json, JsonElement? vendors, long offset, DateTimeOffset? timestamp) {
        var payload = CanonicalEventJson.TryParse(eventType, json);
        if (payload is null) return null;
        _rules?.RestoreServerFacts(payload, vendors, null);
        var at = CanonicalEventTime.Of(payload) ?? timestamp ?? time.GetUtcNow();
        var projected = TranscriptChat.Project(new CanonicalEvent(eventType, payload, Guid.Empty, at), _rules, _scheduled);
        // A hidden record can still carry a run's end.
        return projected.Envelopes.Count == 0 && projected.SubmittedInputs.Count == 0 && projected.Runs.Count == 0
            ? null
            : new(projected, offset);
    }

    public void Dispose() {
        _accessSubscription.Dispose();
        DenyCopy();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
