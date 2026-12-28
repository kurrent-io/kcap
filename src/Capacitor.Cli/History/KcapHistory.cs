using Capacitor.Cli.Core.History;
using Capacitor.Cli.Sqlite;
using Capacitor.Cli.Sqlite.History;

namespace Capacitor.Cli.History;

/// <summary>Local history under the SQLite engine <c>kcap</c> runs, which is not the daemon's.</summary>
static class KcapHistory {
    public static ISessionHistory Open(string path, TimeProvider time) => new SqliteSessionHistory(path, LoadEngine, time);

    static bool LoadEngine() {
        SqliteNativeResolver.Register();

        return true;
    }
}
