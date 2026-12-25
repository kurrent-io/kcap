using Capacitor.Cli.Core.History;
using Capacitor.Cli.Sqlite;
using Capacitor.Cli.Sqlite.History;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>Local history under the SQLite engine the daemon runs, which is not <c>kcap</c>'s.</summary>
static class DaemonHistory {
    public static ISessionHistory Open(string path, TimeProvider time) => new SqliteSessionHistory(path, () => SqliteEngine.TryUsePlatformLibrary(time), time);
}
