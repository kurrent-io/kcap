using System.Reflection;
using System.Runtime.InteropServices;
using SQLitePCL;

namespace Capacitor.Cli.Sqlite;

/// <summary>
/// The SQLite engine of the process, chosen before its first connection and then frozen, so nothing that runs later can
/// switch it under an open connection. On macOS it is the operating system's own library, which the hardened runtime's
/// library validation admits. Elsewhere it is the e_sqlite3 shipped beside the binary.
/// </summary>
public static class SqliteEngine {
    const string SystemLibrary = "/usr/lib/libsqlite3.dylib";

    static readonly Lock Gate = new();

    static volatile bool _chosen;
    static          bool _systemResolverSet;

    /// <summary>Loads the engine unless it is loaded already. Call it before anything opens a connection.</summary>
    /// <exception cref="DllNotFoundException">The library is missing or cannot be loaded.</exception>
    public static void Use() {
        if (_chosen) return;

        lock (Gate) {
            if (_chosen) return;

            if (OperatingSystem.IsMacOS()) {
                UseSystemLibrary();
                raw.SetProvider(new SQLite3Provider_sqlite3());
            } else {
                raw.SetProvider(new SQLite3Provider_e_sqlite3());
            }

            raw.FreezeProvider();
            _chosen = true;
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
