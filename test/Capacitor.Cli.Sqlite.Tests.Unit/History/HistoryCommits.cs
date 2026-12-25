using System.Text.Json;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Transcripts;
using Capacitor.Cli.Sqlite.History;

namespace Capacitor.Cli.Sqlite.Tests.Unit.History;

/// <summary>Stores and commits for the history tests, with events that say only what the store looks at.</summary>
static class HistoryCommits {
    public static readonly HistorySource Root = new("codex", "a1b2c3d4e5f60718293a4b5c6d7e8f90", null);

    public static HistorySource Agent(string id) => Root with { AgentId = id };

    public static SqliteSessionHistory Store(string path, Action<CommitPoint>? reached = null, long? maxPages = null) =>
        new(path, Engine, TimeProvider.System, reached, maxPages);

    public static bool Engine() {
        SqliteNativeResolver.Register();

        return true;
    }

    /// <summary>Opens for a writer nobody else took the source from.</summary>
    public static Task<SourceCheckpoint?> OpenAsync(this ISessionHistory history, HistorySource source, CancellationToken ct) =>
        history.OpenAsync(source, static () => true, ct);

    /// <summary>Commits for a writer the source is still with.</summary>
    public static Task<HistoryCommitResult> CommitAsync(this ISessionHistory history, HistorySource source, HistoryCommit commit, CancellationToken ct) =>
        history.CommitAsync(source, commit, static () => true, ct);

    public static Guid Id(int n) => new(n, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1]);

    public static CanonicalBatchEvent Message(int line, string text, Guid? id = null, string? recordedAt = "2026-01-01T00:00:00Z", DateTimeOffset? at = null) => new() {
        Type            = "UserMessageReceived",
        Payload         = JsonSerializer.SerializeToElement(new Dictionary<string, string> {
            ["text"] = text, ["timestamp"] = (at ?? DateTimeOffset.UnixEpoch).ToString("O"),
        }),
        EventId         = id ?? Id(line + 1),
        Line            = line,
        Timestamp       = at ?? DateTimeOffset.UnixEpoch,
        RecordTimestamp = recordedAt,
    };

    /// <summary>A commit of the lines up to <paramref name="nextLine"/>, whose state says so.</summary>
    public static HistoryCommit Through(this SourceCheckpoint from, int nextLine, params CanonicalBatchEvent[] events) =>
        from.With(nextLine, new Dictionary<string, string> { ["next"] = $"{nextLine}" }, events);

    public static HistoryCommit With(this SourceCheckpoint from, int nextLine, Dictionary<string, string> state, params CanonicalBatchEvent[] events) =>
        new(from, new SourceCursor(nextLine, nextLine * 100L), 1, state, events);

    public static async Task<List<RecordedEvent>> EventsAsync(this ISessionHistory history, HistorySource source) =>
        await history.ReadAsync(source.SessionId, 0, CancellationToken.None).ToListAsync();

    public static string Text(this RecordedEvent e) => e.Event.Payload.GetProperty("text").GetString()!;
}
