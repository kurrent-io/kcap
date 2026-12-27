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

    const string Unreadable  = "its file could not be read";
    const string ChangedLine = "a line already placed came back changed";

    readonly string _path;
    readonly TimeProvider _time;
    readonly ILogger _logger;
    readonly string _key;
    readonly bool _keepsUnplaced;
    readonly Lock _gate = new();
    readonly List<InputLogEntry> _entries = [];
    readonly List<InputLogMatch> _matches = [];

    // History can fall behind a session's next process, and its rows then still belong to the one before.
    readonly List<InputLogProcess> _earlier = [];

    // Whether the log has followed a process at all: the lines from before its first are not its to answer for.
    bool _followed;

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

    // A disk that refuses is asked again no more often than this.
    static readonly TimeSpan RetryGap = TimeSpan.FromSeconds(1);

    // History needs what the file says, and it can't be read now. The first change moves it aside, and what it placed is
    // taken back once it can be read.
    bool _unread;
    bool _aside;
    readonly HashSet<string> _taken = new(StringComparer.Ordinal);
    long? _triedAt;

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
    /// the rows of a process that was replaced, or its file could not be read to tell.</summary>
    public bool IsOwed {
        get {
            lock (_gate) {
                CatchUpLocked();

                return _matches.Count > 0 || _earlier.Count > 0 || !IsReadyLocked;
            }
        }
    }

    /// <summary>What it says of a line is what it will say after a restart. False while history needs a file that can't be
    /// read or written</summary>
    public bool IsReady {
        get {
            lock (_gate) {
                CatchUpLocked();

                return IsReadyLocked;
            }
        }
    }

    /// <summary>Records <paramref name="text"/> as about to be pasted, on disk before the paste can start</summary>
    /// <returns>The entry's place, for <see cref="MarkWritten"/> or <see cref="Abandon"/></returns>
    public long AppendPending(InputAuthor author, string text) {
        lock (_gate) {
            CatchUpLocked();

            _followed = true;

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
            if (SuspendLocked(reason) || !IsReadyLocked) Persist();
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

                if (EarlierLocked(lineNumber) is { } changed ? SuspendEarlierLocked(changed, ChangedLine) : SuspendLocked(ChangedLine)) Persist();
            }

            if (personText is null || !CoversLocked(lineNumber)) return null;
            if (EarlierLocked(lineNumber) is { } earlier) return MatchEarlierLocked(earlier, lineNumber, rawLine, personText);
            if (_suspended is { } already) return Unplace(lineNumber, rawLine, already);
            if (_entries.Count == 0) return Unplace(lineNumber, rawLine, "a person-authored row has no message to match");

            if (_entries[0].TextHash != TextHash(personText)) return Unplace(lineNumber, rawLine, "a person-authored row is not the next message");

            return PlaceLocked(_entries, lineNumber, rawLine);
        }
    }

    LineStamp? PlaceLocked(List<InputLogEntry> entries, int lineNumber, string rawLine) {
        var next = entries[0];
        entries.RemoveAt(0);
        _matches.Add(new InputLogMatch(lineNumber, Hash(rawLine), next.DispatchId, next.AgentId, next.Local));
        Persist();

        return Stamp(lineNumber, next.DispatchId, next.AgentId, next.Local);
    }

    // What it can't place says nothing about the process that came after.
    LineStamp? MatchEarlierLocked(InputLogProcess process, int lineNumber, string rawLine, string personText) {
        // With a log still unread, where one process ended and the next began is not known, and what can't be written down a
        // restart would answer otherwise.
        if (!_aside && !_writeFailing && process is { Suspended: null, Entries: [var next, ..] entries } && next.TextHash == TextHash(personText)) return PlaceLocked(entries, lineNumber, rawLine);

        SuspendEarlierLocked(process, "a person-authored row is not the next message");
        MarkUnplacedLocked(lineNumber, rawLine);
        Persist();

        return LineStamp.Unplaced(lineNumber);
    }

    InputLogProcess? EarlierLocked(int lineNumber) =>
        lineNumber >= _firstLine ? null : _earlier.Find(process => Covers(process, lineNumber));

    bool SuspendEarlierLocked(InputLogProcess process, string reason) {
        if (process.Suspended is not null) return false;

        _earlier[_earlier.IndexOf(process)] = process with { Suspended = reason, Entries = [] };
        LogSuspended(_key, reason);

        return true;
    }

    /// <summary>The server or the spool holds every line through <paramref name="throughLine"/>, so their match records
    /// go</summary>
    public void Acknowledge(int throughLine) {
        lock (_gate) {
            CatchUpLocked();
            if (throughLine <= _acknowledgedThrough) return;

            _acknowledgedThrough = throughLine;
            if (_matches.RemoveAll(match => match.Line <= throughLine) + _earlier.RemoveAll(process => process.EndLine <= throughLine + 1) > 0) Persist();
        }
    }

    /// <summary>A new process is about to replace the session's last one, which can add no row now. Stamping
    /// starts again from <paramref name="firstLine"/>, the first line the old process didn't write. Its open entries go,
    /// unless they are kept for history that has yet to read its rows</summary>
    /// <param name="claimed">This daemon records the process from its first line. Otherwise a recorder that starts past
    /// it suspends stamping, because another one read the lines in between and the rows of their messages with them</param>
    public void ResetForNewProcess(int firstLine, bool claimed = true) {
        lock (_gate) {
            CatchUpLocked();

            // Another recorder read the lines of a process nobody followed here.
            if (_keepsUnplaced && _followed && !_unfollowed && firstLine > Math.Max(_firstLine, _acknowledgedThrough + 1))
                _earlier.Add(new InputLogProcess(_firstLine, firstLine, _suspended, _suspended is null ? [.. _entries] : []));

            _followed = true;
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

    bool IsReadyLocked => !_unread && !_aside && !(_keepsUnplaced && _writeFailing);

    bool CoversLocked(int lineNumber) {
        if (_unfollowed) FollowLocked(lineNumber);

        return lineNumber > _acknowledgedThrough && (lineNumber >= _firstLine || EarlierLocked(lineNumber) is not null);
    }

    // The first line a recorder asks about is where it started reading.
    void FollowLocked(int lineNumber) {
        _unfollowed = false;
        if (lineNumber > _firstLine) SuspendLocked("the process's first lines were recorded before this daemon took the session");
        Persist();
    }

    void Update(long position, Func<InputLogEntry, InputLogEntry>? change) {
        lock (_gate) {
            var entries = _earlier.Select(process => process.Entries!).FirstOrDefault(open => open.Exists(entry => entry.Position == position)) ?? _entries;
            var index   = entries.FindIndex(entry => entry.Position == position);

            if (index < 0) {
                if (!IsReadyLocked) Persist();

                return;
            }

            if (change is null) entries.RemoveAt(index);
            else entries[index] = change(entries[index]);

            Persist();
        }
    }

    LineStamp Unplace(int lineNumber, string rawLine, string reason) {
        var changed = SuspendLocked(reason);

        if (_keepsUnplaced) {
            MarkUnplacedLocked(lineNumber, rawLine);
            changed = true;
        }

        if (changed) Persist();

        return LineStamp.Unplaced(lineNumber);
    }

    void MarkUnplacedLocked(int lineNumber, string rawLine) =>
        _matches.Add(new InputLogMatch(lineNumber, Hash(rawLine), DispatchId: null, AgentId: null, Local: false) { Unplaced = true });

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

    /// <summary><see cref="IsOwed"/> of the log at <paramref name="path"/>, whose files are <paramref name="files"/>, without
    /// opening it. A damaged one has no answer left to give</summary>
    public static bool IsOwedAt(string path, IEnumerable<string> files) =>
        files.Any(file => file != path) || !TryRead(path, out _, out var state) || state is { Matches.Count: > 0 } or { Earlier.Count: > 0 };

    /// <summary>Whether a log is at <paramref name="path"/>, one moved aside included, or can't be told not to be</summary>
    public static bool MayBeAt(string path) => MayBeThere(path) || MayHaveAside(path);

    /// <summary>Deletes the log at <paramref name="path"/>, and any moved aside with it</summary>
    public static void DeleteAt(string path) {
        File.Delete(path);
        foreach (var aside in AsideOf(path)) File.Delete(aside);
    }

    /// <summary>What an unreadable log's name ends with once it is moved aside. Each gets a name of its own, so none
    /// takes the place of another</summary>
    internal const string AsideSuffix = ".unread";

    /// <summary>The path of the log <paramref name="file"/> is, or was moved aside from. Null for any other file</summary>
    public static string? PathOf(string file) {
        if (file.EndsWith(AsideSuffix, StringComparison.Ordinal)) file = Path.ChangeExtension(file[..^AsideSuffix.Length], null);

        return file.EndsWith(".json", StringComparison.Ordinal) ? file : null;
    }

    static string NewAsideOf(string path) => $"{path}.{Guid.NewGuid():N}{AsideSuffix}";

    static string[] AsideOf(string path) {
        try {
            return Directory.GetFiles(Path.GetDirectoryName(path)!, $"{Path.GetFileName(path)}.*{AsideSuffix}");
        } catch (DirectoryNotFoundException) {
            return [];
        }
    }

    static bool MayHaveAside(string path) {
        try {
            return AsideOf(path).Length > 0;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return true;
        }
    }

    static bool MayBeThere(string path) {
        try {
            return HistoryLocation.IsThere(path);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return true;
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
            if (!File.Exists(_path)) return;

            TryRead(_path, out _, out var state);
            LoadLocked(state);

            return;
        }

        _unread = true;
        _aside  = MayHaveAside(_path);
        CatchUpLocked();
        if (_unread) SuspendLocked(Unreadable);
    }

    void CatchUpLocked() {
        if (!_keepsUnplaced || _retired || IsReadyLocked) return;
        if (_triedAt is { } tried && _time.GetElapsedTime(tried) < RetryGap) return;

        _triedAt = _time.GetTimestamp();

        // After a failed write what happened since is here alone, so the file goes aside like any other.
        if (_unread && !_writeFailing) ReadLocked();
        if (_writeFailing) Persist();
        if (_aside && !_unread && !_writeFailing) TakeBackLocked();
    }

    void ReadLocked() {
        if (!TryRead(_path, out var there, out var state)) return;

        var acknowledged = _acknowledgedThrough;

        _unread      = false;
        _suspended   = null;
        _suspendedAt = null;

        if (there) LoadLocked(state);
        else if (_aside) SuspendLocked("its file was moved aside and none was written since");

        _acknowledgedThrough = Math.Max(acknowledged, _acknowledgedThrough);
        _matches.RemoveAll(match => match.Line <= _acknowledgedThrough);
        _earlier.RemoveAll(process => process.EndLine <= _acknowledgedThrough + 1);
    }

    void TakeBackLocked() {
        string[] asides;

        try {
            asides = AsideOf(_path);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return;
        }

        var left = false;

        foreach (var aside in asides.Where(aside => !_taken.Contains(aside))) {
            if (!TakePlacedLocked(aside)) {
                left = true;

                continue;
            }

            Persist();
            if (_writeFailing) return;

            _taken.Add(aside);

            try {
                File.Delete(aside);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                // Taking it back again after a restart changes nothing.
            }
        }

        _aside = left;
    }

    /// <summary>Takes what the log at <paramref name="path"/> placed, and the messages of each process a later one is known to
    /// have replaced. The last one's may have gone to a process that is over, so without that they stay behind</summary>
    /// <returns>False when it can't be read now</returns>
    bool TakePlacedLocked(string path) {
        if (!TryRead(path, out _, out var state)) return false;
        if (state is not { Matches: { } matches }) return true;

        _firstLine           = Math.Max(_firstLine, state.FirstLine);
        _acknowledgedThrough = Math.Max(_acknowledgedThrough, state.AcknowledgedThrough);
        _nextPosition        = Math.Max(_nextPosition, state.NextPosition);

        foreach (var match in matches.Where(match => match?.LineHash is not null)) {
            // Without the file the row was given to no one, so what the file says of it counts.
            if (!match.Unplaced) _matches.RemoveAll(known => known.Unplaced && known.Line == match.Line && known.LineHash == match.LineHash);
            if (!_matches.Exists(known => known.Line == match.Line && known.LineHash == match.LineHash)) _matches.Add(match);
        }

        _matches.RemoveAll(match => match.Line <= _acknowledgedThrough);

        foreach (var process in state.Earlier ?? []) TakeRecoveredLocked(process);

        if (state is { Unfollowed: false, Entries: { } open }) {
            var replaced = _earlier.Select(process => process.FirstLine).Append(_firstLine).Where(line => line > state.FirstLine).DefaultIfEmpty(state.FirstLine).Min();
            TakeRecoveredLocked(new InputLogProcess(state.FirstLine, replaced, state.Suspended, open));
        }

        return true;
    }

    void TakeRecoveredLocked(InputLogProcess? process) {
        if (process is null || process.EndLine <= Math.Max(process.FirstLine, _acknowledgedThrough + 1)) return;

        // Taken again after a restart, one that is here already may have had rows placed since. What was sent while the file
        // was out of reach stands under no known first line, and nothing says which of the two a row there answers.
        if (_earlier.Exists(known => known.FirstLine == process.FirstLine || known.Suspended == Unreadable && Covers(known, process.FirstLine))) return;

        // A process that began inside another's lines ended it there.
        for (var i = 0; i < _earlier.Count; i++)
            if (Covers(_earlier[i], process.FirstLine)) _earlier[i] = _earlier[i] with { EndLine = process.FirstLine };

        var taken = Checked(process);

        // A row given to no one while the file was out of reach may have answered any of its messages.
        if (_matches.Exists(match => match.Unplaced && Covers(taken, match.Line))) taken = taken with { Suspended = taken.Suspended ?? Unreadable, Entries = [] };

        // Its places are the last daemon's, and this one can have given out the same.
        _earlier.Add(taken with { Entries = [.. taken.Entries!.Select(entry => entry with { Position = -1 })] });
    }

    static bool Covers(InputLogProcess process, int lineNumber) => lineNumber >= process.FirstLine && lineNumber < process.EndLine;

    /// <summary>Makes room for a new file where one stands that history still needs</summary>
    void MakeRoomLocked() {
        if (!TakePlacedLocked(_path)) {
            File.Move(_path, NewAsideOf(_path));
            _aside = true;
        }

        _unread = false;
    }

    void LoadLocked(InputLogState? state) {
        if (state is not { Entries: { } entries, Matches: { } matches }
         || entries.Any(entry => entry?.TextHash is null) || matches.Any(match => match?.LineHash is null)) {
            SuspendLocked(Unreadable);

            return;
        }

        _followed            = true;
        _firstLine           = state.FirstLine;
        _acknowledgedThrough = state.AcknowledgedThrough;
        _nextPosition        = state.NextPosition;
        _suspended           = state is { Unfollowed: true, Suspended: AwaitingFirstRecorder } ? null : state.Suspended;
        _suspendedAt         = state.SuspendedAt;
        _unfollowed          = state.Unfollowed;
        _entries.AddRange(entries);
        _matches.AddRange(_keepsUnplaced ? matches : matches.Where(match => !match.Unplaced));

        if (InDoubt(_entries) is { } doubt) SuspendLocked(doubt);

        if (!_keepsUnplaced) return;

        _earlier.AddRange((state.Earlier ?? []).OfType<InputLogProcess>().Select(Checked));
    }

    /// <summary><paramref name="process"/> as a file held it, suspended when its messages are in doubt</summary>
    InputLogProcess Checked(InputLogProcess process) {
        var open   = process.Entries ?? [];
        var reason = process.Suspended ?? (open.Any(entry => entry?.TextHash is null) ? Unreadable : InDoubt(open));

        return process with { Suspended = reason, Entries = reason is null ? open : [] };
    }

    /// <summary>Why a restart leaves it open which of <paramref name="entries"/> a row is, or null</summary>
    string? InDoubt(List<InputLogEntry> entries) {
        if (entries.Any(entry => !entry.Written)) return "a message may or may not have reached the terminal before a restart";

        // The server may have the first one's row with the match never written down, and its recorder then reads the
        // second's row first. Of messages with different words, a row can only fit its own.
        return _keepsUnplaced && entries.DistinctBy(entry => entry.TextHash).Count() < entries.Count
            ? "two messages with the same words were open before a restart"
            : null;
    }

    // A write the disk refuses leaves the file behind what is held here, and a crash would then recover the older
    // state, so nothing more is stamped.
    void Persist() {
        if (_retired) return;

        try {
            var directory = Path.GetDirectoryName(_path)!;
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, OwnerOnly | UnixFileMode.UserExecute);

            if (_unread) MakeRoomLocked();

            var suspended = _suspended ?? (_unfollowed ? AwaitingFirstRecorder : null);
            var state     = new InputLogState(_firstLine, _acknowledgedThrough, _nextPosition, suspended, _suspendedAt, [.. _entries], _unfollowed,
                _earlier.Count == 0 ? null : [.. _earlier], [.. _matches]);

            AtomicFile.Replace(_path, JsonSerializer.Serialize(state, InputLogJsonContext.Default.InputLogState), OwnerOnly, followLink: false, durable: true);
            _writeFailing = false;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            if (!_writeFailing) LogUnwritable(ex, _key, _path);
            _writeFailing = true;
            SuspendLocked("its file could not be written");
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Stamping {Key}'s rows is suspended until its next process: {Reason}")]
    partial void LogSuspended(string key, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stamping {Key}'s rows starts again from line {FirstLine} for a new process")]
    partial void LogReset(string key, int firstLine);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The input log of {Key} at {Path} could not be written, so its rows go unstamped")]
    partial void LogUnwritable(Exception ex, string key, string path);
}
