using System.Reflection;
using System.Runtime.InteropServices;
using SQLitePCL;

namespace Capacitor.Cli.Sqlite;

/// <summary>
/// The SQLite engine <c>kcap-daemon</c> runs, chosen once per process before its first connection and then frozen,
/// so nothing that runs later can switch it under an open connection.
///
/// <para>On macOS it is the operating system's own library. The daemon is signed with the hardened runtime and no
/// entitlements, so library validation refuses an e_sqlite3 that Apple did not sign and kcap's team did not either.
/// Elsewhere it is e_sqlite3, resolved by <see cref="SqliteNativeResolver"/> as <c>kcap</c> resolves it.</para>
///
/// <para><c>kcap</c> must not call this: its e_sqlite3 bundle sets the provider on the first connection, and choosing
/// here first would move it to another engine.</para>
/// </summary>
public static class SqliteEngine {
    const string SystemLibrary = "/usr/lib/libsqlite3.dylib";

    // A failed load, off macOS usually a download the network refused, waits this long before the next attempt, so an
    // offline daemon does not fetch on every read.
    static readonly TimeSpan RetryGap = TimeSpan.FromMinutes(15);

    static readonly Lock Gate = new();

    static bool            _chosen;
    static bool            _systemResolverSet;
    static DateTimeOffset? _retryAt;

    /// <summary>Whether the engine is loaded. False when loading it failed: the caller reads nothing, and a later call
    /// tries again once the retry gap has passed.</summary>
    public static bool TryUsePlatformLibrary(TimeProvider time) {
        lock (Gate) {
            if (_chosen) return true;
            if (_retryAt is { } retryAt && time.GetUtcNow() < retryAt) return false;

            try {
                if (OperatingSystem.IsMacOS()) {
                    UseSystemLibrary();
                    raw.SetProvider(new SQLite3Provider_sqlite3());
                } else {
                    SqliteNativeResolver.Register();
                    raw.SetProvider(new SQLite3Provider_e_sqlite3());
                }

                raw.FreezeProvider();

                return _chosen = true;
            } catch (Exception) {
                _retryAt = time.GetUtcNow() + RetryGap;

                return false;
            }
        }
    }

    // Loads the system library by its path rather than by a search, which tries the binary's own directory first.
    static void UseSystemLibrary() {
        if (_systemResolverSet) return;

        NativeLibrary.SetDllImportResolver(typeof(SQLite3Provider_sqlite3).Assembly, ResolveSystemLibrary);
        _systemResolverSet = true;
    }

    static IntPtr ResolveSystemLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath) =>
        libraryName == "sqlite3" ? NativeLibrary.Load(SystemLibrary) : IntPtr.Zero;
}
