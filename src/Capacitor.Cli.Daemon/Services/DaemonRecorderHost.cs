using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Core.Harness.Titles;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.PrDetection;
using Capacitor.Cli.Sqlite;
using Capacitor.Cli.Sqlite.Harness.Antigravity;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>What one recorder asks of the daemon. The sessions it records have no child scan, so the members for one
/// answer in kind. A SQLite store is read through <see cref="SqliteEngine"/>, which loads nothing until the first read.</summary>
/// <param name="cursor">Where Cursor keeps the store its composer titles are read from.</param>
/// <param name="kcapCli">The CLI beside this binary, which kcap's git hook runs; null when there is none, so no
/// commit counts as covered.</param>
/// <param name="hookFile">The file kcap's git hook lives in.</param>
/// <param name="stop">Finishes this recorder's source.</param>
/// <param name="handOffTitle">Starts the <c>kcap</c> command that finishes a title, given the session, the vendor and
/// the transcript's path.</param>
internal sealed class DaemonRecorderHost(
        ConfigRoot config, CursorPaths cursor, string? kcapCli, string hookFile, TimeProvider time, Action stop, Action<string, string, string> handOffTitle, Action<string> log,
        CommandRunner? run = null) : IRecorderHost {
    // The daemon hears of its agent's exit through the runtime, and watches a terminal session's process itself; the
    // recorder's stop comes from there.
    public void ArmProcessWatches() { }

    public void StopRun() => stop();

    public void HandOffTitle(string sessionId, string vendor, string transcriptPath) => handOffTitle(sessionId, vendor, transcriptPath);

    public Task<bool> StartChildAsync(RecordingSource child) {
        log($"A scan asked for a recorder for {child.Key}, and the daemon starts none for a scan");

        return Task.FromResult(false);
    }

    public Task<bool> StopChildAsync(string key) => Task.FromResult(true);

    public Task<bool> FinishGrokChildAsync(string sessionId, string parentTranscript, string childSessionId, string? agentType) => Task.FromResult(true);

    public IHarnessTitleStore? OpenSqliteTitleStore(string vendor, string transcriptPath) =>
        SqliteTitleStores.For(vendor, transcriptPath, cursor) is { } store ? new EngineFirst(store, time) : null;

    public IReadOnlyList<(long Idx, string Line)> ReadAntigravityUsage(string dbPath, long afterIdx, string? createdAt) =>
        SqliteEngine.TryUsePlatformLibrary(time) ? AntigravityGenMetadataDb.ReadUsageLines(dbPath, afterIdx, createdAt) : [];

    public AntigravityLineage? ReadAntigravityLineage(string dbPath) =>
        SqliteEngine.TryUsePlatformLibrary(time) ? AgyConversationDb.Lineage(dbPath) : null;

    public Task<CommitObservation> ObserveCommitsAsync(string sessionId, string? agentId, string? cwd) =>
        kcapCli is null
            ? Task.FromResult<CommitObservation>(new CommitObservation.Uncovered())
            : GitHookProbe.ObservationAsync(config, sessionId, agentId, cwd, Claimed, kcapCli, hookFile, time, run);

    public Task<bool> CoversCommitsAsync(string sessionId, string? cwd) =>
        kcapCli is null ? Task.FromResult(false) : GitHookProbe.CoversAsync(sessionId, cwd, Claimed, kcapCli, hookFile, time, run);

    // The daemon's spool drain loop delivers the workspace spool on its own cadence.
    public Task DrainWorkspaceAsync() => Task.CompletedTask;

    // A hosted session runs under the agent process this daemon started, whatever its hooks have got round to claiming,
    // and a terminal session is handed over only by a hook that found its Claude process, which it claims first.
    static bool Claimed(SessionId session) => true;

    sealed class EngineFirst(IHarnessTitleStore store, TimeProvider time) : IHarnessTitleStore {
        public bool RecordsChangeTime => store.RecordsChangeTime;

        public StoreTitle? Read() => SqliteEngine.TryUsePlatformLibrary(time) ? store.Read() : null;
    }
}
