using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Skills;
using Capacitor.Models.Transcripts.UserMessages;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// The messages this daemon wrote to one hosted session's terminal, in the order it wrote them, and the rows already
/// placed against them, so a person-authored row can carry the message it came from. Exact or nothing: a row it can't
/// account for suspends it, and only the session's next process ends a suspension. Every person-authored row it can't
/// place, suspended or not, is marked unplaced, so the server credits it to no one rather than to the session's owner
/// when nothing else claims it. Its file holds hashes, never text,
/// and is rewritten whole after every change, so a crash leaves the last state whole. Each suspension and each reset is
/// logged once, so the sessions it gave up on can be counted from the daemon's log
/// </summary>
internal sealed partial class InputLog {
    const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    // An unfollowed log's file carries this as its suspension, so a daemon that reads no Unfollowed stamps nothing from it.
    const string AwaitingFirstRecorder = "no recorder has asked about the process's lines yet";

    readonly string _path;
    readonly TimeProvider _time;
    readonly ILogger _logger;
    readonly string _key;
    readonly bool _keepsUnplaced;
    readonly Lock _gate = new();
    readonly List<InputLogEntry> _entries = [];
    readonly List<InputLogMatch> _matches = [];

    int _firstLine;
    // A line at or below it is the server's already, so a rewind that delivers it again must not place it against a
    // later entry. Written only beside another change: after a restart the new process's first line covers it.
    int _acknowledgedThrough = -1;
    long _nextPosition;
    string? _suspended;
    DateTimeOffset? _suspendedAt;
    bool _unfollowed;
    bool _retired;
    bool _writeFailing;

    // History needs what the file says, and it can't be read now. Until it is, the file is left as it is, and what happens
    // meanwhile is only kept here. The marker says that something did, for a daemon that starts before the file has it.
    bool _unread;
    bool _missed;
    bool _marked;
    bool _unmarkedKnown;
    int? _missedReset;

    /// <summary>Loads what <paramref name="path"/> holds. A file that can't be read loads suspended, and so does one
    /// whose last entry may or may not have reached the terminal</summary>
    /// <param name="keepsUnplaced">Keeps the rows it marked unplaced too, for this machine's history, which can read them
    /// after the next process started the log over. A row only sent is then no longer the log's to answer for</param>
    /// <param name="key">The source it stamps, as its log lines name it; its file's name when not given</param>
    public InputLog(string path, TimeProvider time, ILogger? logger = null, bool keepsUnplaced = false, string? key = null) {
        _path          = path;
        _time          = time;
        _logger        = logger ?? NullLogger.Instance;
        _keepsUnplaced = keepsUnplaced;
        _key           = key ?? Path.GetFileNameWithoutExtension(path);

        Load();
    }

    public bool IsSuspended {
        get {
            lock (_gate) return _suspended is not null;
        }
    }

    /// <summary>A reader of the lines, the server's or this machine's history, has yet to take some decision made here, or
    /// its file could not be read to tell.</summary>
    public bool IsOwed {
        get {
            lock (_gate) {
                CatchUpLocked();

                return _matches.Count > 0 || _unread;
            }
        }
    }

    /// <summary>What it says of a line is what its file says of it. False while history needs the file and it can't be read</summary>
    public bool IsReady {
        get {
            lock (_gate) {
                CatchUpLocked();

                return !_unread;
            }
        }
    }

    /// <summary>Records <paramref name="text"/> as about to be pasted, on disk before the paste can start</summary>
    /// <returns>The entry's place, for <see cref="MarkWritten"/> or <see cref="Abandon"/></returns>
    public long AppendPending(InputAuthor author, string text) {
        lock (_gate) {
            CatchUpLocked();

            var position = _nextPosition++;
            _entries.Add(new InputLogEntry(position, author.DispatchId, author.AgentId, author.IsOwner, TextHash(BracketedPaste.Content(text)), Written: false, _time.GetUtcNow()));
            Persist();

            return position;
        }
    }

    /// <summary>The paste and its submit went out. A row read first has already retired the entry</summary>
    public void MarkWritten(long position) => Update(position, entry => entry with { Written = true });

    /// <summary>The paste never started, so no row comes for it</summary>
    public void Abandon(long position) => Update(position, null);

    public void Suspend(string reason) {
        lock (_gate) {
            if (SuspendLocked(reason)) Persist();
        }
    }

    /// <summary>Whether a line with no match record is this log's to answer for: one of the process it follows that the
    /// server does not hold yet. A caller can skip reading any other</summary>
    public bool Covers(int lineNumber) {
        lock (_gate) {
            CatchUpLocked();

            return CoversLocked(lineNumber);
        }
    }

    /// <summary>The stamp for the row <paramref name="rawLine"/> records, or null. A line placed before answers from its
    /// match record and consumes nothing. Otherwise a person-authored row the log covers, given by
    /// <paramref name="personText"/>, is compared with the oldest open entry, Pending or Written, since the row can be read
    /// before the write is marked: a match retires the entry, and anything else suspends. A row that takes no entry is
    /// marked unplaced, and so is every one while the log is suspended</summary>
    public LineStamp? Match(int lineNumber, string rawLine, string? personText) {
        lock (_gate) {
            CatchUpLocked();

            // Most lines are no person's and were never placed, and hashing one costs its whole length.
            if (_matches.Exists(match => match.Line == lineNumber)) {
                var lineHash = Hash(rawLine);

                if (_matches.Find(match => match.Line == lineNumber && match.LineHash == lineHash) is { } placed)
                    return placed.Unplaced ? LineStamp.Unplaced(lineNumber) : Stamp(lineNumber, placed.DispatchId, placed.AgentId, placed.Local);

                if (SuspendLocked("a line already placed came back changed")) Persist();
            }

            if (personText is null || !CoversLocked(lineNumber)) return null;
            if (_suspended is { } already) return Unplace(lineNumber, rawLine, already);
            if (_entries.Count == 0) return Unplace(lineNumber, rawLine, "a person-authored row has no message to match");

            var next = _entries[0];
            if (next.TextHash != TextHash(personText)) return Unplace(lineNumber, rawLine, "a person-authored row is not the next message");

            _entries.RemoveAt(0);
            _matches.Add(new InputLogMatch(lineNumber, Hash(rawLine), next.DispatchId, next.AgentId, next.Local));

            // After a restart history could not be told what the server was, so neither is told who sent it.
            if (!Persist() && _keepsUnplaced) {
                _matches.RemoveAt(_matches.Count - 1);

                return Unplace(lineNumber, rawLine, "its file could not be written");
            }

            return Stamp(lineNumber, next.DispatchId, next.AgentId, next.Local);
        }
    }

    /// <summary>The server or the spool holds every line through <paramref name="throughLine"/>, so their match records
    /// go</summary>
    public void Acknowledge(int throughLine) {
        lock (_gate) {
            CatchUpLocked();
            if (throughLine <= _acknowledgedThrough) return;

            _acknowledgedThrough = throughLine;
            if (_matches.RemoveAll(match => match.Line <= throughLine) > 0) Persist();
        }
    }

    /// <summary>A new process is about to replace the session's last one, which can add no row now. Its open entries
    /// go, and stamping starts again from <paramref name="firstLine"/>, the first line the old process didn't write</summary>
    /// <param name="claimed">This daemon records the process from its first line. Otherwise a recorder that starts past
    /// it suspends stamping, because another one read the lines in between and the rows of their messages with them</param>
    public void ResetForNewProcess(int firstLine, bool claimed = true) {
        lock (_gate) {
            CatchUpLocked();

            if (_unread) {
                _missedReset = firstLine;
                Persist();

                return;
            }

            _entries.Clear();
            _suspended   = null;
            _suspendedAt = null;
            _firstLine   = firstLine;
            _unfollowed  = !claimed;
            Persist();
            LogReset(_key, firstLine);
        }
    }

    /// <summary>Its file was deleted, so nothing writes it again and nothing is stamped from it</summary>
    internal void Retire() {
        lock (_gate) {
            _retired   = true;
            _suspended ??= "its session's recording finished";
        }
    }

    bool CoversLocked(int lineNumber) {
        if (_unfollowed) FollowLocked(lineNumber);

        return lineNumber >= _firstLine && lineNumber > _acknowledgedThrough;
    }

    // The first line a recorder asks about is where it started reading.
    void FollowLocked(int lineNumber) {
        _unfollowed = false;
        if (lineNumber > _firstLine) SuspendLocked("the process's first lines were recorded before this daemon took the session");
        Persist();
    }

    void Update(long position, Func<InputLogEntry, InputLogEntry>? change) {
        lock (_gate) {
            var index = _entries.FindIndex(entry => entry.Position == position);
            if (index < 0) return;

            if (change is null) _entries.RemoveAt(index);
            else _entries[index] = change(_entries[index]);

            Persist();
        }
    }

    LineStamp Unplace(int lineNumber, string rawLine, string reason) {
        var changed = SuspendLocked(reason);

        if (_keepsUnplaced) {
            _matches.Add(new InputLogMatch(lineNumber, Hash(rawLine), DispatchId: null, AgentId: null, Local: false) { Unplaced = true });
            changed = true;
        }

        if (changed) Persist();

        return LineStamp.Unplaced(lineNumber);
    }

    bool SuspendLocked(string reason) {
        if (_suspended is not null) return false;

        _suspended   = reason;
        _suspendedAt = _time.GetUtcNow();
        LogSuspended(_key, reason);

        return true;
    }

    static LineStamp? Stamp(int lineNumber, Guid? dispatchId, string? agentId, bool local) =>
        dispatchId is null && !local ? null : new LineStamp(lineNumber, dispatchId, agentId, local);

    // Both sides in the receipt form, so what Claude Code rewrites as it records a paste doesn't tell them apart.
    static string TextHash(string text) => Hash(ReceiptText.Of(text));

    static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary><see cref="IsOwed"/> of the log at <paramref name="path"/>, without opening it. A damaged one has no answer
    /// left to give</summary>
    public static bool IsOwedAt(string path) => !TryRead(path, out _, out var state) || state is { Matches.Count: > 0 };

    /// <summary>Whether a log may be at <paramref name="path"/>: one is, one was missed, or neither can be told now</summary>
    public static bool MayBeAt(string path) => !TryFind(path, out var there) || there || !TryFind(MarkerOf(path), out var missed) || missed;

    /// <summary>Deletes the log at <paramref name="path"/> with its marker</summary>
    public static void DeleteAt(string path) {
        File.Delete(path);
        if (File.Exists(MarkerOf(path))) File.Delete(MarkerOf(path));
    }

    // In a directory of its own, since the log's may be what can't be reached.
    static string MarkerOf(string path) => Path.Combine($"{Path.GetDirectoryName(path)}-missed", Path.GetFileName(path));

    /// <summary>False when it can't be told whether <paramref name="path"/> is there</summary>
    static bool TryFind(string path, out bool there) {
        there = false;

        try {
            there = HistoryLocation.IsThere(path);

            return true;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    /// <summary>False when the file can't be read now. A damaged one gives no state</summary>
    static bool TryRead(string path, out bool there, out InputLogState? state) {
        there = true;
        state = null;

        try {
            state = JsonSerializer.Deserialize(File.ReadAllText(path), InputLogJsonContext.Default.InputLogState);
        } catch (JsonException) {
        } catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) {
            there = false;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return false;
        }

        return true;
    }

    void Load() {
        if (!_keepsUnplaced) {
            // One left by a daemon that kept history holds for this one too.
            _missed = _marked = File.Exists(MarkerOf(_path));

            if (File.Exists(_path)) {
                TryRead(_path, out _, out var state);
                LoadLocked(state);
            }

            if (_missed) DropMissedLocked();

            return;
        }

        _unread = true;
        CatchUpLocked();
        if (_unread) SuspendLocked("its file could not be read");
    }

    void CatchUpLocked() {
        if (_unread) ReadAgainLocked();

        // Tried again until the file is whole, or the marker says it isn't.
        if (_missed) Persist();
    }

    /// <summary>Another try at a file that couldn't be read. Its placements stand, and with them those made meanwhile. A
    /// message sent or a process started meanwhile is not in it, so then nothing is placed until the next process</summary>
    void ReadAgainLocked() {
        if (!TryRead(_path, out var there, out var state) || !TryFind(MarkerOf(_path), out var marked)) return;

        var placed       = _matches.ToArray();
        var acknowledged = _acknowledgedThrough;

        _missed     |= marked;
        _marked     |= marked;
        _unread      = false;
        _suspended   = null;
        _suspendedAt = null;
        _entries.Clear();
        _matches.Clear();
        if (there) LoadLocked(state);

        if (!_missed && acknowledged <= _acknowledgedThrough) return;

        _acknowledgedThrough = Math.Max(acknowledged, _acknowledgedThrough);
        _matches.AddRange(placed.Where(match => !_matches.Exists(known => known.Line == match.Line)).ToArray());
        _matches.RemoveAll(match => match.Line <= _acknowledgedThrough);

        if (_missed) DropMissedLocked();

        Persist();
    }

    void DropMissedLocked() {
        _entries.Clear();
        _firstLine   = _missedReset ?? _firstLine;
        _unfollowed  = false;
        _missedReset = null;
        SuspendLocked("its file went without some of what happened");
    }

    void LoadLocked(InputLogState? state) {
        if (state is not { Entries: { } entries, Matches: { } matches }
         || entries.Any(entry => entry?.TextHash is null) || matches.Any(match => match?.LineHash is null)) {
            SuspendLocked("its file could not be read");

            return;
        }

        _firstLine           = state.FirstLine;
        _acknowledgedThrough = state.AcknowledgedThrough;
        _nextPosition        = state.NextPosition;
        _suspended           = state is { Unfollowed: true, Suspended: AwaitingFirstRecorder } ? null : state.Suspended;
        _suspendedAt         = state.SuspendedAt;
        _unfollowed          = state.Unfollowed;
        _entries.AddRange(entries);
        _matches.AddRange(_keepsUnplaced ? matches : matches.Where(match => !match.Unplaced));

        if (_entries.Any(entry => !entry.Written)) SuspendLocked("a message may or may not have reached the terminal before a restart");
    }

    // A write the disk refuses leaves the file behind what is held here, and a crash would then recover the older
    // state, so nothing more is stamped.
    bool Persist() {
        if (_retired) return true;

        if (_unread) {
            MarkMissed();

            return false;
        }

        var suspended = _suspended ?? (_unfollowed ? AwaitingFirstRecorder : null);
        var state     = new InputLogState(_firstLine, _acknowledgedThrough, _nextPosition, suspended, _suspendedAt, [.. _entries], _unfollowed, [.. _matches]);

        try {
            var directory = Path.GetDirectoryName(_path)!;
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, OwnerOnly | UnixFileMode.UserExecute);

            AtomicFile.Replace(_path, JsonSerializer.Serialize(state, InputLogJsonContext.Default.InputLogState), OwnerOnly, followLink: false, durable: true);
            _writeFailing = false;

            if (_missed) File.Delete(MarkerOf(_path));
            _missed = _marked = false;

            return true;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            if (!_writeFailing) LogUnwritable(ex, _key, _path);
            _writeFailing = true;
            SuspendLocked("its file could not be written");
            if (_keepsUnplaced) MarkMissed();

            return false;
        }
    }

    // Without it the next daemon would take the file for the whole story, and could give a new process's row to a message
    // the last one was sent.
    void MarkMissed() {
        _missed = true;
        if (_marked) return;

        try {
            var marker    = MarkerOf(_path);
            var directory = Path.GetDirectoryName(marker)!;
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, OwnerOnly | UnixFileMode.UserExecute);

            AtomicFile.Replace(marker, "", OwnerOnly, followLink: false, durable: true);
            _marked        = true;
            _unmarkedKnown = false;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            if (!_unmarkedKnown) LogUnmarked(ex, _key);
            _unmarkedKnown = true;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Stamping {Key}'s rows is suspended until its next process: {Reason}")]
    partial void LogSuspended(string key, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stamping {Key}'s rows starts again from line {FirstLine} for a new process")]
    partial void LogReset(string key, int firstLine);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Nothing could be left to say that the input log of {Key} is behind")]
    partial void LogUnmarked(Exception ex, string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The input log of {Key} at {Path} could not be written, so its rows go unstamped")]
    partial void LogUnwritable(Exception ex, string key, string path);
}
