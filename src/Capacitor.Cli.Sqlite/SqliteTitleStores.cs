using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Core.Harness.Titles;
using Capacitor.Cli.Sqlite.Harness.Antigravity;
using Capacitor.Cli.Sqlite.Harness.Cursor;

namespace Capacitor.Cli.Sqlite;

/// <summary>The vendors that keep a session's title in a SQLite store, for both recorder hosts.</summary>
public static class SqliteTitleStores {
    /// <summary>Null for a vendor with no SQLite store, or when its store has no place on this machine.</summary>
    public static IHarnessTitleStore? For(string vendor, string transcriptPath, CursorPaths cursor) => vendor switch {
        "antigravity" => AntigravitySummaryTitle.ForTranscript(transcriptPath),
        "cursor"      => CursorComposerTitle.ForTranscript(cursor, transcriptPath),
        _             => null,
    };
}
