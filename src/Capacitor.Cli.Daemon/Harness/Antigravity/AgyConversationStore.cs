using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core.Harness.Gemini;
using Capacitor.Cli.Sqlite;
using Capacitor.Cli.Sqlite.Harness.Antigravity;

namespace Capacitor.Cli.Daemon.Harness.Antigravity;

/// <summary>The conversation databases agy keeps under one launch's home.</summary>
internal sealed class AgyConversationStore(string home, TimeProvider time) : IAgyConversationStore {
    readonly AntigravityPaths _paths = new(new GeminiPaths(new UserHome(home), null));

    public string? LatestModel(string conversationId) =>
        DbPath(conversationId) is { } db ? AgyConversationDb.LatestModel(db) : null;

    public string? ToolResultText(string conversationId, long stepIndex) =>
        DbPath(conversationId) is { } db ? AgyConversationDb.ToolResultText(db, stepIndex) : null;

    // The id comes from agy's output and names a file under the home, so only an id shaped as agy's are is used.
    string? DbPath(string conversationId) =>
        Guid.TryParse(conversationId, out _) && SqliteEngine.TryUsePlatformLibrary(time) ? _paths.CliConversationDb(conversationId) : null;
}
