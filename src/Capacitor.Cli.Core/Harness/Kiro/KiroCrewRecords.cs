using System.Globalization;
using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Harness.Kiro;

/// <summary>Reads Kiro Crew's JSON state files, which Crew may be rewriting while they are read.</summary>
static class KiroCrewRecords {
    /// <summary>Crew's records are a few KB; anything far larger is not one and is not parsed.</summary>
    const long MaxRecordBytes = 1024 * 1024;

    /// <summary>Shared read-write, so the reader never blocks Crew's own write on Windows; anything
    /// unparseable (a half-written file) is simply absent.</summary>
    public static JsonObject? Read(string path) {
        try {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxRecordBytes) return null;

            using var reader = new StreamReader(stream);

            return JsonNode.Parse(reader.ReadToEnd()) as JsonObject;
        } catch {
            return null;
        }
    }

    /// <summary>The first line of a JSONL file Crew may be rewriting, under the same rules as <see cref="Read"/>.</summary>
    public static JsonObject? ReadFirstLine(string path) {
        try {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);

            return reader.ReadLine() is { Length: <= (int)MaxRecordBytes } line ? JsonNode.Parse(line) as JsonObject : null;
        } catch {
            return null;
        }
    }

    /// <summary>When a Kiro session was created: from its Kiro CLI <c>{sid}.json</c>, else from its KAS
    /// <c>session.json</c>.</summary>
    /// <param name="sessionsDir">Kiro CLI's <c>sessions/cli</c>; KAS keeps its sessions beside it.</param>
    public static DateTimeOffset? SessionCreatedAt(string sessionsDir, Guid session) =>
        TimeOf(Read(Path.Combine(sessionsDir, $"{session:D}.json")), "created_at")
     ?? (Path.GetDirectoryName(sessionsDir) is { } root && KiroKasSessions.Find(root, session) is { } kas
            ? TimeOf(Read(KiroKasSessions.MetadataPath(kas)), "createdAt")
            : null);

    static DateTimeOffset? TimeOf(JsonObject? meta, string key) =>
        meta is not null
     && StringOf(meta, key) is { } raw
     && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;

    public static string? StringOf(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>A session id in either form Crew records: a bare UUID, or KAS's <c>sess_</c> and a UUID.</summary>
    public static Guid? GuidOf(JsonObject obj, string key) => KiroSessionId.Parse(StringOf(obj, key));

    public static DateTimeOffset? EpochOf(JsonObject obj, string key) {
        if (obj[key] is not JsonValue v || !v.TryGetValue<double>(out var seconds) || double.IsNaN(seconds) || double.IsInfinity(seconds)) return null;

        try {
            return DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000));
        } catch (ArgumentOutOfRangeException) {
            return null;
        }
    }
}
