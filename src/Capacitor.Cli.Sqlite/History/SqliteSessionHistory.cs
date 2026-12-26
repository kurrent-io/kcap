using System.Runtime.CompilerServices;
using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Transcripts;
using Capacitor.Models.Transcripts;
using Eventuous;
using Eventuous.Sqlite;
using Microsoft.Data.Sqlite;

namespace Capacitor.Cli.Sqlite.History;

/// <summary>
/// Session history in one SQLite database through Eventuous. A commit appends to a session's event stream, the source's
/// private stream and the session's control stream in one transaction, each at the version it was read at, so it either
/// holds the events with the continuation that produced them or neither.
///
/// <para>The source's version is the fence: every opening moves it, so a writer that lost its source can commit nothing.
/// Another source of the session moves only the other two, and the commit is then made again on top of it.</para>
/// </summary>
public sealed class SqliteSessionHistory : ISessionHistory, IDisposable {
    /// <summary>The layout this build reads and writes, kept in the database's <c>user_version</c>.</summary>
    const int Format = 1;

    const int SchemaVersion = 2;
    const int PageSize      = 500;

    // Other sources of the session can win a race this often only if something is wrong.
    const int MaxAttempts = 200;

    // The state's changes are kept until they outgrow the whole, and never fewer than this.
    const long MinChangesPerSnapshot = 64 * 1024;

    static readonly Schema Schema = new();

    readonly string            _path;
    readonly string            _connectionString;
    readonly Func<bool>        _loadEngine;
    readonly TimeProvider      _time;
    readonly HistoryEventStore _store;
    readonly SemaphoreSlim     _opening = new(1, 1);

    volatile bool _ready;

    /// <param name="path">The database; its directory is made owner-only, and refused if others can read it.</param>
    /// <param name="loadEngine">Loads the process's SQLite engine, which differs between <c>kcap</c> and its daemon. False
    /// when it cannot be loaded now.</param>
    public SqliteSessionHistory(string path, Func<bool> loadEngine, TimeProvider time) : this(path, loadEngine, time, null) { }

    internal SqliteSessionHistory(string path, Func<bool> loadEngine, TimeProvider time, Action<CommitPoint>? reached, long? maxPages = null) {
        _path             = path;
        _loadEngine       = loadEngine;
        _time             = time;
        Reached           = reached;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 10 }.ToString();

        _store = new HistoryEventStore(_connectionString, new RawRowSerializer {
            Writing = reached is null ? null : row => { if (row.Type == ControlRow.Committed) reached(CommitPoint.InTransaction); },
        }, time, maxPages);
    }

    Action<CommitPoint>? Reached { get; }

    public Task<SourceCheckpoint?> OpenAsync(HistorySource source, Func<bool> mayOpen, CancellationToken ct) => GuardAsync(async () => {
        var streams = new SessionStreams(source.SessionId);

        for (var attempt = 0; attempt < MaxAttempts; attempt++) {
            var (control, versions) = await ReadHeadsAsync(streams, source.Key, ct).ConfigureAwait(false);
            if (control?.Row.Disabled == true || !mayOpen()) return null;

            var recording = control?.Row.Row.Recording ?? Guid.NewGuid();
            var last      = await LoadAsync(streams, source, recording, versions.Source, ct).ConfigureAwait(false);
            var opened    = last with { Generation = last.Generation + 1, Version = last.Version + 1 };

            var appended = await TryAppendAsync([
                Append(streams.Source(source.Key), last.Version, [Row(SourceRow.Opened, RowOf(opened, [], []))]),
                Append(streams.Control, versions.Control, [Row(ControlRow.Opened, ControlRowOf(source, opened, opened.Cursor.NextLine))]),
            ], ct).ConfigureAwait(false);

            if (appended) return opened;

            await YieldAsync(attempt, ct).ConfigureAwait(false);
        }

        throw Contended();
    });

    public Task<SourceCheckpoint?> ReloadAsync(HistorySource source, int generation, CancellationToken ct) => GuardAsync(async () => {
        var streams             = new SessionStreams(source.SessionId);
        var (control, versions) = await ReadHeadsAsync(streams, source.Key, ct).ConfigureAwait(false);
        if (control is not { } last || last.Row.Disabled) return null;

        var checkpoint = await LoadAsync(streams, source, last.Row.Row.Recording, versions.Source, ct).ConfigureAwait(false);

        return checkpoint.Generation == generation ? checkpoint : null;
    });

    public Task<HistoryCommitResult> CommitAsync(HistorySource source, HistoryCommit commit, Func<bool> mayCommit, CancellationToken ct) => GuardAsync<HistoryCommitResult>(async () => {
        var streams = new SessionStreams(source.SessionId);
        var from    = commit.From;

        for (var attempt = 0; attempt < MaxAttempts; attempt++) {
            var (control, versions) = await ReadHeadsAsync(streams, source.Key, ct).ConfigureAwait(false);

            if (control is not { } last || last.Row.Disabled) return new(HistoryCommitOutcome.Disabled);
            if (versions.Source != from.Version) return new(HistoryCommitOutcome.Superseded);

            var fresh = await SortOutAsync(streams, source, commit.Events, ct).ConfigureAwait(false);
            if (fresh.Conflict is { } line) return new(HistoryCommitOutcome.Conflict, Line: line);
            if (fresh.Spent.Count > 0) return new(HistoryCommitOutcome.DispatchSpent, Spent: fresh.Spent);

            var position = fresh.Events.Count > 0 ? versions.Events + fresh.Events.Count : Math.Max(from.Position, fresh.HeldAt);
            var (next, row) = Advance(commit, position);

            List<NewStreamAppend> appends = [];
            if (fresh.Events.Count > 0) appends.Add(Append(streams.Events, versions.Events, [.. fresh.Events.Select(e => EventRow(source, e))]));
            if (fresh.Attachments.Count > 0) appends.Add(Append(streams.Attachments, null, [.. fresh.Attachments.Select(a => AttachmentRow(source, a))]));
            if (fresh.Dispatches.Count > 0) appends.Add(Append(streams.Dispatches, null, [.. fresh.Dispatches.Select(d => DispatchRowOf(source, d.Id, d.Line))]));
            appends.Add(Append(streams.Source(source.Key), from.Version, [row]));
            appends.Add(Append(streams.Control, versions.Control, [Row(ControlRow.Committed, ControlRowOf(source, next, from.Cursor.NextLine))]));

            if (!mayCommit()) return new(HistoryCommitOutcome.Superseded);

            if (await TryAppendAsync(appends, ct).ConfigureAwait(false)) {
                Reached?.Invoke(CommitPoint.Committed);
                if (next.Cost.Changes == 0) await DropCoveredAsync(streams.Source(source.Key), next.Version, ct).ConfigureAwait(false);

                return new(HistoryCommitOutcome.Committed, next);
            }

            await YieldAsync(attempt, ct).ConfigureAwait(false);
        }

        throw Contended();
    });

    public async IAsyncEnumerable<RecordedEvent> ReadAsync(string sessionId, int fromPosition, [EnumeratorCancellation] CancellationToken ct) {
        var streams = new SessionStreams(sessionId);

        for (var from = Math.Max(0, fromPosition);;) {
            var start = from;
            var page  = await GuardAsync(() => ReadPageAsync(streams.Events, start, ct)).ConfigureAwait(false);
            if (page.Length == 0) yield break;

            foreach (var stored in page) {
                yield return await GuardAsync(() => EventOfAsync(streams, stored, ct)).ConfigureAwait(false);
            }

            from = (int)page[^1].Revision + 1;
        }
    }

    public async IAsyncEnumerable<InputRange> ReadRangesAsync(string sessionId, [EnumeratorCancellation] CancellationToken ct) {
        var streams = new SessionStreams(sessionId);

        for (var from = 0;;) {
            var start = from;
            var page  = await GuardAsync(() => ReadPageAsync(streams.Control, start, ct)).ConfigureAwait(false);
            if (page.Length == 0) yield break;

            foreach (var stored in page) {
                var row = (RawRow)stored.Payload!;
                if (row.Type != ControlRow.Committed) continue;

                var range = await GuardAsync(() => Task.FromResult(Parse(row.Json, HistoryJsonContext.Default.ControlRow))).ConfigureAwait(false);
                yield return new(range.Source, range.FromLine, range.ToLine, range.Position);
            }

            from = (int)page[^1].Revision + 1;
        }
    }

    public Task<bool> DisableAsync(string sessionId, CancellationToken ct) => GuardAsync(async () => {
        if (!HistoryLocation.IsThere(_path)) return false;

        var             streams    = new SessionStreams(sessionId);
        await using var connection = await _store.ConnectAsync(ct).ConfigureAwait(false);

        bool known;

        // Every connection overwrites what it deletes, and the log keeps no copy: disabling is how a person takes a session back.
        await using (var transaction = connection.BeginTransaction()) {
            var held = connection.Scalar($"SELECT stream_id FROM {Schema.StreamsTable} WHERE stream_name = @control", ("@control", streams.Control)) as long?;

            var control = held ?? (long)connection.Scalar(
                $"INSERT INTO {Schema.StreamsTable} (stream_name, version) VALUES (@control, -1) RETURNING stream_id", ("@control", streams.Control))!;

            known = held is not null;

            var version   = (long)connection.Scalar($"SELECT version FROM {Schema.StreamsTable} WHERE stream_id = @id", ("@id", control))!;
            var recording = LastControl(connection, control) is { } last ? last.Row.Recording : Guid.Empty;

            const string ours = "stream_name IN (@events, @attachments, @dispatches) OR substr(stream_name, 1, length(@sources)) = @sources";
            ReadOnlySpan<(string, object)> names = [
                ("@events", streams.Events), ("@attachments", streams.Attachments), ("@dispatches", streams.Dispatches), ("@sources", streams.Sources),
            ];

            connection.Execute($"DELETE FROM {Schema.MessagesTable} WHERE stream_id IN (SELECT stream_id FROM {Schema.StreamsTable} WHERE {ours})", names);
            connection.Execute($"DELETE FROM {Schema.StreamsTable} WHERE {ours}", names);
            connection.Execute($"DELETE FROM {Schema.MessagesTable} WHERE stream_id = @id", ("@id", control));

            connection.Execute(
                $"""
                 INSERT INTO {Schema.MessagesTable} (message_id, message_type, stream_id, stream_position, json_data, created)
                 VALUES (@message, @type, @id, @position, @json, strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
                 """,
                ("@message", Guid.NewGuid().ToString()), ("@type", ControlRow.Disabled), ("@id", control), ("@position", version + 1),
                ("@json", JsonSerializer.Serialize(new ControlRow(recording, "", 0, 0, 0, -1), HistoryJsonContext.Default.ControlRow)));
            connection.Execute($"UPDATE {Schema.StreamsTable} SET version = @version WHERE stream_id = @id", ("@version", version + 1), ("@id", control));

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        // The log still has the deleted rows until it is emptied, which a reader can prevent. Asking again finishes it.
        if (connection.Scalar("PRAGMA wal_checkpoint(TRUNCATE)") is not 0L)
            throw new HistoryException(HistoryBlockReason.StorageUnavailable, $"Local history at {_path} deleted a session, but is in use and may still hold its data");

        return known;
    });

    public void Dispose() {
        using var connection = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(connection);
        _opening.Dispose();
    }

    /// <summary>The session's last control row and the versions a commit has to find, read together.</summary>
    async Task<((ControlHead Row, int Version)? Control, StreamVersions Versions)> ReadHeadsAsync(SessionStreams streams, string sourceKey, CancellationToken ct) {
        await using var connection  = await _store.ConnectAsync(ct).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: true);

        int VersionOf(string stream) =>
            connection.Scalar($"SELECT version FROM {Schema.StreamsTable} WHERE stream_name = @name", ("@name", stream)) is long version ? (int)version : -1;

        var versions = new StreamVersions(VersionOf(streams.Events), VersionOf(streams.Source(sourceKey)), VersionOf(streams.Control));

        return connection.Scalar($"SELECT stream_id FROM {Schema.StreamsTable} WHERE stream_name = @name", ("@name", streams.Control)) is long id
            && LastControl(connection, id) is { } last
            ? ((last, versions.Control), versions)
            : (null, versions);
    }

    static ControlHead? LastControl(SqliteConnection connection, long streamId) {
        using var command = connection.Command(
            $"SELECT message_type, json_data FROM {Schema.MessagesTable} WHERE stream_id = @id ORDER BY stream_position DESC LIMIT 1", ("@id", streamId));
        using var reader = command.ExecuteReader();

        return reader.Read()
            ? new(Parse(reader.GetString(1), HistoryJsonContext.Default.ControlRow), reader.GetString(0) == ControlRow.Disabled)
            : null;
    }

    /// <summary>The source's continuation, from its last snapshot and the changes after it.</summary>
    async Task<SourceCheckpoint> LoadAsync(SessionStreams streams, HistorySource source, Guid recording, int version, CancellationToken ct) {
        if (version < 0) return new(recording, 0, -1, -1, SourceCursor.Start, 0, new Dictionary<string, string>(StringComparer.Ordinal), default);

        var  rows   = new Stack<(string Type, string Json)>();
        long oldest = version;

        for (var from = version; from >= 0 && (rows.Count == 0 || rows.Peek().Type != SourceRow.Snapshot); from -= PageSize) {
            await foreach (var stored in _store.ReadEventsBackwards(new(streams.Source(source.Key)), new(from), PageSize, ct).ConfigureAwait(false)) {
                var row = (RawRow)stored.Payload!;
                rows.Push((row.Type, row.Json));
                oldest = stored.Revision;

                if (row.Type == SourceRow.Snapshot) break;
            }
        }

        // Rows are dropped only below a snapshot.
        if (rows.Count == 0 || rows.Peek().Type != SourceRow.Snapshot && oldest != 0 || rows.Count != version - oldest + 1)
            throw Damaged(source, "rows are missing from its saved state");

        var         state = new Dictionary<string, string>(StringComparer.Ordinal);
        var         cost  = default(SnapshotCost);
        SourceRow?  last  = null;

        foreach (var (type, json) in rows) {
            last = Parse(json, HistoryJsonContext.Default.SourceRow);

            if (type == SourceRow.Snapshot) {
                state.Clear();
                cost = new(json.Length, 0);
            } else {
                cost = cost with { Changes = cost.Changes + json.Length };
            }

            foreach (var key in last.Removed ?? []) state.Remove(key);
            foreach (var (key, value) in last.Set ?? []) state[key] = value;
        }

        if (last!.Digest != StateDigest.Of(last.Generation, last.Cursor, last.Position, last.StateVersion, state))
            throw Damaged(source, "its saved continuation does not match its digest");

        return new(recording, last.Generation, version, last.Position, last.Cursor, last.StateVersion, state, cost);
    }

    /// <summary>The checkpoint after <paramref name="commit"/>, and the source row that takes the last one there.</summary>
    static (SourceCheckpoint Next, NewStreamEvent Row) Advance(HistoryCommit commit, int position) {
        var last    = commit.From;
        var set     = commit.State.Where(e => !last.State.TryGetValue(e.Key, out var was) || was != e.Value).ToDictionary(StringComparer.Ordinal);
        var removed = last.State.Keys.Where(key => !commit.State.ContainsKey(key)).ToList();

        var next = last with {
            Version = last.Version + 1, Position = position, Cursor = commit.Cursor, StateVersion = commit.StateVersion, State = commit.State,
        };

        var changes = JsonSerializer.Serialize(RowOf(next, set, removed), HistoryJsonContext.Default.SourceRow);
        var cost    = last.Cost with { Changes = last.Cost.Changes + changes.Length };

        if (cost.Changes <= Math.Max(MinChangesPerSnapshot, cost.Snapshot)) return (next with { Cost = cost }, Row(SourceRow.Advanced, changes));

        var whole = JsonSerializer.Serialize(RowOf(next, new(commit.State, StringComparer.Ordinal), []), HistoryJsonContext.Default.SourceRow);

        return (next with { Cost = new(whole.Length, 0) }, Row(SourceRow.Snapshot, whole));
    }

    static SourceRow RowOf(SourceCheckpoint checkpoint, Dictionary<string, string> set, List<string> removed) =>
        new(checkpoint.Generation, checkpoint.Cursor, checkpoint.Position, checkpoint.StateVersion,
            StateDigest.Of(checkpoint.Generation, checkpoint.Cursor, checkpoint.Position, checkpoint.StateVersion, checkpoint.State),
            set.Count > 0 ? set : null, removed.Count > 0 ? removed : null);

    static ControlRow ControlRowOf(HistorySource source, SourceCheckpoint checkpoint, int fromLine) =>
        new(checkpoint.Recording, source.Key, checkpoint.Generation, fromLine, checkpoint.Cursor.NextLine, checkpoint.Position);

    /// <summary>What of <paramref name="events"/> the store does not hold yet. A repeat with the same content adds nothing,
    /// so it brings no attachment and takes no dispatch either.</summary>
    async Task<FreshRows> SortOutAsync(SessionStreams streams, HistorySource source, IReadOnlyList<CanonicalBatchEvent> events, CancellationToken ct) {
        var fresh = new FreshRows([], [], [], [], HeldAt: -1, Conflict: null);
        if (events.Count == 0) return fresh;

        await using var connection = await _store.ConnectAsync(ct).ConfigureAwait(false);

        var added      = new Dictionary<Guid, CanonicalBatchEvent>();
        var attached   = new Dictionary<Guid, CanonicalBatchAttachment>();
        var dispatched = new HashSet<Guid>();

        foreach (var evt in events) {
            if (added.TryGetValue(evt.EventId, out var repeated)) {
                if (!SameContent(repeated, evt) || !SameAttachments(repeated.Attachments, evt.Attachments)) return fresh with { Conflict = evt.Line };

                continue;
            }

            if (Find(connection, streams.Events, RowId(source, evt.EventId)) is { } held) {
                var envelope = EnvelopeOf(held.Envelope);
                if (!SameContent(EventOf(held.Type, held.Json, envelope, []), evt)
                 || !SameAttachments(StoredAttachments(connection, streams, source, envelope.Attachments), evt.Attachments))
                    return fresh with { Conflict = evt.Line };

                fresh = fresh with { HeldAt = Math.Max(fresh.HeldAt, held.Position) };

                continue;
            }

            added.Add(evt.EventId, evt);
            fresh.Events.Add(evt);

            // Another event can name the same attachment, which has to be the same bytes.
            foreach (var attachment in evt.Attachments ?? []) {
                var stored = attached.TryGetValue(attachment.Id, out var seen) ? seen
                    : Find(connection, streams.Attachments, RowId(source, attachment.Id)) is { } row ? Parse(row.Json, HistoryJsonContext.Default.CanonicalBatchAttachment)
                    : null;

                if (stored is null) fresh.Attachments.Add(attachment);
                else if (!Same(stored, attachment)) return fresh with { Conflict = evt.Line };

                attached[attachment.Id] = attachment;
            }

            // The first line to bring a dispatch has its credit, in one commit as across them.
            if (evt.Stamp?.DispatchId is { } dispatch) {
                if (Find(connection, streams.Dispatches, dispatch) is null && dispatched.Add(dispatch)) fresh.Dispatches.Add((dispatch, evt.Line));
                else fresh.Spent.Add(evt.EventId);
            }
        }

        return fresh;
    }

    /// <summary>Whether two sightings of one event id say the same. Where the line falls, who is credited for it and
    /// whether its usage is a repeat follow from when it was read, as does its time when the record carries none. So a
    /// usage counts the same whether it was applied or left out for repeating the record before it.</summary>
    static bool SameContent(CanonicalBatchEvent held, CanonicalBatchEvent evt) =>
        held.Type == evt.Type && held.CausedBy == evt.CausedBy && held.RecordTimestamp == evt.RecordTimestamp
     && Same(UsageOf(held), UsageOf(evt))
     && (held.VendorMetadata?.Count ?? 0) == (evt.VendorMetadata?.Count ?? 0)
     && (held.VendorMetadata ?? []).All(e => evt.VendorMetadata!.TryGetValue(e.Key, out var value) && JsonElement.DeepEquals(e.Value, value))
     && (JsonElement.DeepEquals(held.Payload, evt.Payload)
      || evt.RecordTimestamp is null && JsonElement.DeepEquals(Untimed(held.Payload), Untimed(evt.Payload)));

    static bool SameAttachments(IReadOnlyList<CanonicalBatchAttachment>? held, CanonicalBatchAttachment[]? attachments) =>
        (held?.Count ?? 0) == (attachments?.Length ?? 0) && (held ?? []).Zip(attachments ?? []).All(pair => Same(pair.First, pair.Second));

    static bool Same(CanonicalBatchAttachment a, CanonicalBatchAttachment b) =>
        a.Id == b.Id && a.MessageId == b.MessageId && a.BlockIndex == b.BlockIndex && a.FileName == b.FileName && a.ContentType == b.ContentType
     && a.Data.AsSpan().SequenceEqual(b.Data);

    /// <summary>The attachments a held event names, as stored.</summary>
    static List<CanonicalBatchAttachment>? StoredAttachments(SqliteConnection connection, SessionStreams streams, HistorySource source, Guid[]? ids) =>
        ids is { Length: > 0 }
            ? [.. ids.Select(id => Find(connection, streams.Attachments, RowId(source, id)) is { } held
                ? Parse(held.Json, HistoryJsonContext.Default.CanonicalBatchAttachment)
                : throw new JsonException("An event's attachment is missing"))]
            : null;

    static RepeatedUsage? UsageOf(CanonicalBatchEvent evt) =>
        evt.RepeatedUsage ?? (evt.Usage is { } usage ? new(usage, evt.CacheCreationTokens) : null);

    static bool Same(RepeatedUsage? a, RepeatedUsage? b) =>
        a is null || b is null ? a is null && b is null : a.CacheCreationTokens == b.CacheCreationTokens && JsonElement.DeepEquals(a.Usage, b.Usage);

    static JsonElement Untimed(JsonElement payload) {
        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer)) {
            writer.WriteStartObject();
            foreach (var property in payload.EnumerateObject()) {
                if (property.Name is not ("timestamp" or "created_at")) property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }

        return Element(buffer.ToArray());
    }

    static HeldRow? Find(SqliteConnection connection, string stream, Guid rowId) {
        using var command = connection.Command(
            $"""
             SELECT m.stream_position, m.message_type, m.json_data, m.json_metadata FROM {Schema.MessagesTable} m
             INNER JOIN {Schema.StreamsTable} s ON m.stream_id = s.stream_id
             WHERE s.stream_name = @name AND m.message_id = @id
             """,
            ("@name", stream), ("@id", rowId.ToString()));
        using var reader = command.ExecuteReader();

        return reader.Read() ? new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)) : null;
    }

    async Task<StreamEvent[]> ReadPageAsync(string stream, int from, CancellationToken ct) {
        List<StreamEvent> page = [];

        try {
            await foreach (var stored in _store.ReadEvents(new(stream), new(from), PageSize, ct).ConfigureAwait(false)) page.Add(stored);
        } catch (StreamNotFound) {
            return [];
        }

        return [.. page];
    }

    async Task<RecordedEvent> EventOfAsync(SessionStreams streams, StreamEvent stored, CancellationToken ct) {
        var row      = (RawRow)stored.Payload!;
        var envelope = EnvelopeOf(RawRowSerializer.Envelope(stored.Metadata));

        List<CanonicalBatchAttachment> attachments = [];

        if (envelope.Attachments is { Length: > 0 } wanted) {
            await using var connection = await _store.ConnectAsync(ct).ConfigureAwait(false);

            foreach (var id in wanted) {
                if (Find(connection, streams.Attachments, RowId(envelope.Source, id)) is not { } held) throw new JsonException("An event's attachment is missing");

                attachments.Add(Parse(held.Json, HistoryJsonContext.Default.CanonicalBatchAttachment));
            }
        }

        return new((int)stored.Revision, envelope.Source, EventOf(row.Type, row.Json, envelope, attachments));
    }

    static HistoryEnvelope EnvelopeOf(string? json) =>
        Parse(json ?? throw new JsonException("An event has no envelope"), HistoryJsonContext.Default.HistoryEnvelope);

    static CanonicalBatchEvent EventOf(string type, string payload, HistoryEnvelope e, List<CanonicalBatchAttachment> attachments) => new() {
        Type                = type,
        Payload             = Element(payload),
        EventId             = e.EventId,
        Line                = e.Line,
        Timestamp           = e.Timestamp,
        RecordTimestamp     = e.RecordTimestamp,
        CausedBy            = e.CausedBy,
        Usage               = e.Usage,
        UsageIsEcho         = e.UsageIsEcho,
        CacheCreationTokens = e.CacheCreationTokens,
        RepeatedUsage       = e.RepeatedUsage,
        VendorMetadata      = e.VendorMetadata,
        Attachments         = attachments.Count > 0 ? [.. attachments] : null,
        Stamp               = e.Stamp,
    };

    static NewStreamEvent EventRow(HistorySource source, CanonicalBatchEvent e) {
        var envelope = new HistoryEnvelope {
            Schema              = SchemaVersion,
            Vendor              = source.Vendor,
            Source              = source.Key,
            EventId             = e.EventId,
            Line                = e.Line,
            Timestamp           = e.Timestamp,
            RecordTimestamp     = e.RecordTimestamp,
            CausedBy            = e.CausedBy,
            Usage               = e.Usage,
            UsageIsEcho         = e.UsageIsEcho,
            CacheCreationTokens = e.CacheCreationTokens,
            RepeatedUsage       = e.RepeatedUsage,
            VendorMetadata      = e.VendorMetadata,
            Stamp               = e.Stamp,
            Attachments         = e.Attachments is { Length: > 0 } attachments ? [.. attachments.Select(a => a.Id)] : null,
        };

        return new(RowId(source, e.EventId), new RawRow(e.Type, e.Payload.GetRawText()),
            RawRowSerializer.Envelope(JsonSerializer.Serialize(envelope, HistoryJsonContext.Default.HistoryEnvelope)));
    }

    static NewStreamEvent AttachmentRow(HistorySource source, CanonicalBatchAttachment attachment) =>
        new(RowId(source, attachment.Id), new RawRow("Attachment", JsonSerializer.Serialize(attachment, HistoryJsonContext.Default.CanonicalBatchAttachment)), []);

    static NewStreamEvent DispatchRowOf(HistorySource source, Guid dispatch, int line) =>
        new(dispatch, new RawRow(DispatchRow.Type, JsonSerializer.Serialize(new DispatchRow(source.Key, line), HistoryJsonContext.Default.DispatchRow)), []);

    static NewStreamEvent Row(string type, SourceRow row) => Row(type, JsonSerializer.Serialize(row, HistoryJsonContext.Default.SourceRow));

    static NewStreamEvent Row(string type, ControlRow row) => Row(type, JsonSerializer.Serialize(row, HistoryJsonContext.Default.ControlRow));

    static NewStreamEvent Row(string type, string json) => new(Guid.NewGuid(), new RawRow(type, json), []);

    static NewStreamAppend Append(string stream, int? expectedVersion, NewStreamEvent[] rows) =>
        new(new(stream), expectedVersion is { } version ? new(version) : ExpectedStreamVersion.Any, rows);

    /// <summary>Two sources of a session can record the same canonical id, as an agent whose transcript copies its parent's
    /// does, and each keeps its own.</summary>
    static Guid RowId(HistorySource source, Guid id) => RowId(source.Key, id);

    static Guid RowId(string sourceKey, Guid id) => TranscriptIds.Sibling(id, sourceKey);

    /// <summary>False when another commit got in between, or brought one of the rows first.</summary>
    async Task<bool> TryAppendAsync(IReadOnlyCollection<NewStreamAppend> appends, CancellationToken ct) {
        try {
            await _store.AppendEvents(appends, ct).ConfigureAwait(false);

            return true;
        } catch (AppendToStreamException) {
            return false;
        }
    }

    // The snapshot is committed already, and a row it covers only takes space: the next snapshot drops it as well.
    async Task DropCoveredAsync(string stream, int snapshot, CancellationToken ct) {
        try {
            await _store.TruncateStream(new(stream), new(snapshot), ExpectedStreamVersion.Any, ct).ConfigureAwait(false);
        } catch (SqliteException) { }
    }

    Task YieldAsync(int attempt, CancellationToken ct) =>
        attempt < 3 ? Task.CompletedTask : Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(1, 10)), _time, ct);

    static T Parse<T>(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class =>
        JsonSerializer.Deserialize(json, type) ?? throw new JsonException("A stored row is empty");

    static JsonElement Element(string json) {
        using var document = JsonDocument.Parse(json);

        return document.RootElement.Clone();
    }

    static JsonElement Element(byte[] json) {
        using var document = JsonDocument.Parse(json);

        return document.RootElement.Clone();
    }

    async Task<T> GuardAsync<T>(Func<Task<T>> work) {
        try {
            if (!_ready) await PrepareAsync().ConfigureAwait(false);

            return await work().ConfigureAwait(false);
        } catch (Exception e) when (Reason(e) is { } reason) {
            throw new HistoryException(reason, $"Local history at {_path}: {(e.GetBaseException()).Message}", e);
        }
    }

    async Task PrepareAsync() {
        await _opening.WaitAsync().ConfigureAwait(false);

        try {
            if (_ready) return;
            if (!_loadEngine()) throw new DllNotFoundException("The SQLite engine could not be loaded");

            OwnerOnlyDirectory.CreateVerified(Path.GetDirectoryName(_path)!);

            // SQLite gives its side files the database's mode.
            if (!File.Exists(_path)) CreateOwnerOnly(_path);

            await using var connection = await _store.ConnectAsync(CancellationToken.None).ConfigureAwait(false);
            var             format     = connection.Scalar("PRAGMA user_version") as long? ?? 0;

            if (format > Format) throw new HistoryException(HistoryBlockReason.StorageUnavailable, $"Local history at {_path} was written by a newer kcap");

            if (format == 0) {
                await Schema.CreateSchema(_connectionString, null, CancellationToken.None).ConfigureAwait(false);
                connection.Execute($"PRAGMA user_version={Format}");
            }

            _ready = true;
        } finally {
            _opening.Release();
        }
    }

    static void CreateOwnerOnly(string path) {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.ReadWrite | FileShare.Delete };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        try {
            new FileStream(path, options).Dispose();
        } catch (IOException) when (File.Exists(path)) {
            // Another process is opening the same store.
        }
    }

    static HistoryException Damaged(HistorySource source, string what) =>
        new(HistoryBlockReason.CheckpointUnusable, $"Local history of {source.SessionId} ({source.Key}) cannot continue: {what}");

    HistoryException Contended() => new(HistoryBlockReason.StorageUnavailable, $"Local history at {_path} kept changing under a commit");

    static HistoryBlockReason? Reason(Exception e) => e switch {
        HistoryException or OperationCanceledException                          => null,
        JsonException                                                           => HistoryBlockReason.CheckpointUnusable,
        SqliteException { SqliteErrorCode: SqliteFull }                         => HistoryBlockReason.StorageFull,
        SqliteException { SqliteErrorCode: SqliteCorrupt or SqliteNotADatabase } => HistoryBlockReason.StorageCorrupt,
        SqliteException or DllNotFoundException or TypeInitializationException  => HistoryBlockReason.StorageUnavailable,
        IOException or UnauthorizedAccessException or InvalidOperationException => HistoryBlockReason.StorageUnavailable,
        { InnerException: { } inner }                                           => Reason(inner),
        _                                                                       => null,
    };

    const int SqliteCorrupt      = 11;
    const int SqliteFull         = 13;
    const int SqliteNotADatabase = 26;
}
