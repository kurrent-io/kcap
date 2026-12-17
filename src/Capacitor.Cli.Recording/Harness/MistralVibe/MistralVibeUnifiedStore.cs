using System.Buffers;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Capacitor.Cli.Core;

namespace Capacitor.Cli.Recording.Harness.MistralVibe;

/// <summary>
/// Reads Mistral Vibe's unified-harness session store — a <c>unified/&lt;session-id&gt;/</c> directory
/// (<c>store_format = mistral.vibe.unified-session-store/v1</c>) — and yields its finished
/// transcript entries as one ordered line stream for
/// <see cref="Capacitor.Models.Transcripts.Harness.MistralVibe.MistralVibeTranscriptEvents"/>.
///
/// <para>The history is folded the way Vibe restores it: <c>CURRENT</c> names a generation whose
/// manifest points at a projection snapshot (inline under <c>snapshot.history.entries</c>, or as an
/// ordered list of pooled <c>chunks/&lt;sha&gt;.json</c>), and exactly one journal segment whose
/// <c>projection_delta</c> records replay on top of it. The chunk pool cannot be read on its own: it
/// also holds the model's checkpoint transcript, the capability catalog, and chunks of older
/// generations.</para>
///
/// <para>An entry is appended while it is still generating and rewritten by <c>replace_entry</c>
/// until its <c>generationStatus</c> is <c>completed</c>, after which Vibe freezes it. Only completed
/// entries are yielded: the projection keys records on the entry id, so an in-progress version
/// recorded first would shadow the finished one.</para>
/// </summary>
public static class MistralVibeUnifiedStore {
    static readonly HashSet<string> TranscriptEntryTypes = new(StringComparer.Ordinal) { "message", "reasoning", "effect" };

    /// <summary>Whether <paramref name="dir"/> is a unified session directory rather than a legacy
    /// <c>session_*</c> folder or a file.</summary>
    public static bool IsUnifiedSession(string dir) =>
        File.Exists(Path.Combine(dir, "CURRENT"))
     || Directory.Exists(Path.Combine(dir, "generations"))
     || Directory.Exists(Path.Combine(dir, "journal"));

    /// <summary>The finished transcript entries of one unified session, in history order.</summary>
    public static IReadOnlyList<string> ReadLines(string sessionDir) => Read(sessionDir).Lines;

    public static MistralVibeSession Read(string sessionDir) {
        var fold = Fold(sessionDir);
        return new(
            [.. fold.Entries.Where(e => e is { IsTranscript: true, Completed: true }).Select(e => e.Raw)],
            fold.Usage,
            [.. fold.Entries.Select(e => e.Subagent).OfType<MistralVibeSubagent>().DistinctBy(s => s.ChildSessionId)],
            fold.FinishedTurn,
            fold.Partial);
    }

    /// <summary>How much of a journal's end <see cref="LatestEntry"/> reads: several times the longest entry, since Vibe
    /// moves a tool result past 16,000 characters out of the entry.</summary>
    const int EntrySearchBytes = 1 << 20;

    /// <summary>The newest version of one entry, as JSON, from the end of the two newest journal segments: Vibe writes an
    /// entry there as it changes, and starts an empty segment each time it publishes. Null when it is not there.</summary>
    public static string? LatestEntry(string sessionDir, string entryId) {
        var journalDir = Path.Combine(sessionDir, "journal");

        try {
            if (entryId.Length == 0 || !Directory.Exists(journalDir)) return null;

            foreach (var segment in Directory.GetFiles(journalDir, "*.jsonl").OrderByDescending(JournalSeq).Take(2))
                if (LatestEntryIn(segment, entryId) is { } entry) return entry;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        return null;
    }

    static string? LatestEntryIn(string segment, string entryId) {
        using var file = new FileStream(segment, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        file.Seek(Math.Max(0, file.Length - EntrySearchBytes), SeekOrigin.Begin);
        using var reader = new StreamReader(file, Encoding.UTF8);

        foreach (var line in reader.ReadToEnd().Split('\n').Reverse()) {
            if (!line.Contains(entryId, StringComparison.Ordinal)) continue;

            // The first line read may start mid-record, and Vibe may still be writing the last.
            JsonDocument record;
            try { record = JsonDocument.Parse(line); } catch (JsonException) { continue; }

            using (record) {
                if (!record.RootElement.IsObject || record.RootElement.Obj("payload")?.Arr("delta") is not { } delta) continue;

                foreach (var op in delta.EnumerateArray().Reverse())
                    if (op.IsObject && op.Obj("entry") is { } entry && entry.Str("id") == entryId) return entry.GetRawText();
            }
        }

        return null;
    }

    readonly record struct HistoryEntry(string? Id, string Raw, bool IsTranscript, bool Completed, MistralVibeSubagent? Subagent);

    /// <summary>The history being folded, and what the session envelope says of its tokens and latest turn.</summary>
    sealed class FoldState {
        public List<HistoryEntry>     Entries { get; } = [];
        public MistralVibeTokenUsage? Usage   { get; private set; }
        public string?                FinishedTurn { get; private set; }
        public bool                   Partial { get; set; }

        public void TakeEnvelope(JsonElement? state) {
            if (MistralVibeTokenUsage.From(state?.Obj("session")?.Obj("tokenUsage")) is { } usage) Usage = usage;
            if (state?.Obj("latestTurn") is { } turn) FinishedTurn = turn.Str("status") is null or "in_progress" ? null : turn.Str("id");
        }
    }

    static HistoryEntry Capture(JsonElement entry) => new(
        entry.Str("id"),
        OneLine(entry),
        entry.Str("type") is { } type && TranscriptEntryTypes.Contains(type),
        entry.Str("generationStatus") is null or "completed",
        entry.Str("type") == "effect" && entry.Obj("detail") is { } detail && detail.Str("childSessionId") is { Length: > 0 } child
            ? new MistralVibeSubagent(child, detail.Obj("input")?.Str("agent") ?? detail.Str("agentName"))
            : null);

    /// <summary>Each entry becomes one JSONL line, so whitespace from a document written indented
    /// must not survive into it.</summary>
    static string OneLine(JsonElement entry) {
        var raw = entry.GetRawText();
        if (raw.AsSpan().IndexOfAny('\n', '\r') < 0) return raw;

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer)) entry.WriteTo(writer);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    static FoldState Fold(string sessionDir) {
        var unread = false;
        var (state, segments) = Snapshot(sessionDir, ref unread);
        state.Partial = unread;
        foreach (var (path, firstSequence) in segments) Replay(path, firstSequence, state);
        return state;
    }

    /// <summary>The published generation's history and the journal segment that continues it. A
    /// session with no readable generation yet replays every segment from an empty history.</summary>
    static (FoldState State, IReadOnlyList<(string Path, long FirstSequence)> Segments) Snapshot(string sessionDir, ref bool unread) {
        using (var current = ReadJson(Path.Combine(sessionDir, "CURRENT"), ref unread)) {
            if (current?.RootElement.Str("generation") is { Length: > 0 } generation && generation.All(char.IsAsciiDigit)
             && Generation(sessionDir, Path.Combine(sessionDir, "generations", generation)) is { } published)
                return published;

            // Vibe may have replaced the generation meanwhile, or changed its shape. The journal does not repeat the
            // history it held, so what follows is not the whole session.
            unread |= current is not null;
        }

        var journalDir = Path.Combine(sessionDir, "journal");
        var segments   = Directory.Exists(journalDir)
            ? Directory.GetFiles(journalDir, "*.jsonl").OrderBy(JournalSeq).Select(f => (f, 0L)).ToList()
            : [];
        return (new FoldState(), segments);
    }

    /// <returns>Null unless every part the generation names is there in a shape this reader knows.</returns>
    static (FoldState, IReadOnlyList<(string, long)>)? Generation(string sessionDir, string generationDir) {
        var unread = false;
        using var manifest = ReadJson(Path.Combine(generationDir, "manifest.json"), ref unread);
        if (manifest?.RootElement.Obj("projection_state") is not { } projection) return null;
        if (FileName(projection.Str("path")) is not { } projectionFile) return null;

        var state   = new FoldState();
        var entries = state.Entries;

        // The envelope rides the projection document whether its history is inline or pooled.
        using var document = ReadJson(Path.Combine(generationDir, projectionFile), ref unread);
        if (document?.RootElement.Obj("snapshot") is not { } snapshot) return null;
        state.TakeEnvelope(snapshot);

        if (projection.Arr("chunks") is { } chunks) {
            foreach (var digest in chunks.EnumerateArray()) {
                if (!digest.IsString || FileName(digest.GetString()) is not { } name) return null;
                // Vibe stores a chunk plain or compressed, and the manifest does not say which.
                var chunkFile = Path.Combine(sessionDir, "chunks", name + ".json");
                using var chunk = ReadJson(chunkFile, ref unread) ?? ReadJson(chunkFile + ".gz", ref unread);
                if (chunk?.RootElement is not { IsArray: true } items) return null;
                entries.AddRange(items.EnumerateArray().Where(i => i.IsObject).Select(Capture));
            }
        } else if (snapshot.Obj("history")?.Arr("entries") is { } inline) {
            entries.AddRange(inline.EnumerateArray().Where(i => i.IsObject).Select(Capture));
        } else {
            return null;
        }

        if (manifest.RootElement.Obj("recovery_journal_segment") is not { } segment
         || segment.Str("path") is not { } relative || !relative.StartsWith("journal/", StringComparison.Ordinal)
         || FileName(relative["journal/".Length..]) is not { } journalFile) return null;

        var first = segment.TryGetProperty("first_sequence", out var f) && f.TryGetInt64(out var n) ? n : 0;

        return (state, [(Path.Combine(sessionDir, "journal", journalFile), first)]);
    }

    /// <summary>Applies one segment's <c>projection_delta</c> ops. A torn final line (Vibe still
    /// appending) or an op naming an absent entry is skipped rather than failing the read.</summary>
    static void Replay(string segmentPath, long firstSequence, FoldState state) {
        IEnumerable<string> lines;
        try {
            lines = File.ReadLinesShared(segmentPath).ToList();
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            state.Partial = true;
            return;
        }

        foreach (var line in lines) {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonDocument record;
            try { record = JsonDocument.Parse(line); } catch (JsonException) { continue; }

            using (record) {
                var root = record.RootElement;
                if (!root.IsObject || root.Str("type") != "projection_delta") continue;
                if (root.TryGetProperty("sequence", out var s) && s.TryGetInt64(out var sequence) && sequence < firstSequence) continue;
                if (root.Obj("payload")?.Arr("delta") is not { } delta) continue;

                foreach (var op in delta.EnumerateArray()) Apply(op, state);
            }
        }
    }

    static void Apply(JsonElement op, FoldState state) {
        var entries = state.Entries;
        switch (op.Str("op")) {
            case "append_entry" when op.Obj("entry") is { } entry:
                entries.Add(Capture(entry));
                break;
            case "replace_entry" when op.Str("id") is { } id && op.Obj("entry") is { } entry:
                var index = entries.FindIndex(e => e.Id == id);
                if (index >= 0) entries[index] = Capture(entry);
                break;
            case "remove_entry" when op.Str("id") is { } id:
                entries.RemoveAll(e => e.Id == id);
                break;
            case "set_history_entries" when op.Arr("entries") is { } all:
                entries.Clear();
                entries.AddRange(all.EnumerateArray().Where(i => i.IsObject).Select(Capture));
                break;
            case "set_envelope":
                state.TakeEnvelope(op.Obj("state"));
                break;
        }
    }

    /// <summary>The working directory Vibe recorded for the session, from <c>meta.json</c> — nested
    /// under <c>environment.working_directory</c>, with <c>origin_directory</c> as the fallback. Null
    /// when the file is missing/unreadable or names none.</summary>
    public static string? ReadCwd(string sessionDir) {
        var unread = false;
        using var meta = ReadJson(Path.Combine(sessionDir, "meta.json"), ref unread);
        return meta?.RootElement is { IsObject: true } root
            ? root.Obj("environment")?.Str("working_directory") ?? root.Str("origin_directory")
            : null;
    }

    /// <param name="unread">Set when the file is there and cannot be read.
    /// <c>File.Exists</c> cannot tell: it is false under a folder that cannot be entered.</param>
    static JsonDocument? ReadJson(string path, ref bool unread) {
        try {
            if (!path.EndsWith(".gz", StringComparison.Ordinal)) return JsonDocument.Parse(File.ReadAllTextShared(path));

            using var gzip = new GZipStream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), CompressionMode.Decompress);
            return JsonDocument.Parse(gzip);
        } catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) {
            return null;
        } catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException) {
            unread = true;
            return null;
        }
    }

    /// <summary>A store-relative name is trusted only as a single path segment.</summary>
    static string? FileName(string? name) =>
        string.IsNullOrEmpty(name) || name is "." or ".." || name.IndexOfAny(['/', '\\']) >= 0 ? null : name;

    static long JournalSeq(string file) =>
        long.TryParse(Path.GetFileNameWithoutExtension(file), out var seq) ? seq : long.MaxValue;
}
