using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Workspace;

namespace Capacitor.Cli.Core;

/// <summary>Finds out whether kcap can write its data by writing some. Nothing about a failure is stored, because the
/// disk that would hold it is the one that failed.</summary>
public static class StorageCheck {
    // More than a nearly full disk can still squeeze into what it has already allocated.
    const int ProbeBytes = 64 * 1024;

    const string ProbePrefix = ".write-check-";

    /// <summary>The folders recording depends on.</summary>
    public static IReadOnlyList<string> Folders(ConfigRoot config) => [
        config.Directory,
        config.Path(HookSpool.DirectoryName),
        config.Path(TranscriptSpool.DirectoryName),
        config.Path(WorkspaceSpool.DirectoryName),
        new HistoryLocation(config).Root,
    ];

    /// <summary>The first folder that refuses a write, or null. A folder that isn't there yet is skipped.</summary>
    public static StorageProblem? Run(IEnumerable<string> folders) {
        foreach (var folder in folders)
            if (Probe(folder) is { } kind) return new(kind, folder);

        return null;
    }

    static string? Probe(string folder) {
        try {
            if (!HistoryLocation.IsThere(folder)) return null;

            using var file = new FileStream(
                Path.Combine(folder, $"{ProbePrefix}{Guid.NewGuid():N}"),
                new FileStreamOptions {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Delete, BufferSize = 0, Options = FileOptions.DeleteOnClose,
                });
            file.Write(new byte[ProbeBytes]);

            return null;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return KindOf(e);
        }
    }

    /// <summary>Null for a failure that says nothing about space or permissions, such as too many open files, since the
    /// user can't act on it here.</summary>
    internal static string? KindOf(Exception e) => e switch {
        UnauthorizedAccessException => StorageProblemKinds.Denied,
        IOException io when OperatingSystem.IsWindows() => (io.HResult & 0xFFFF) switch {
            39 or 112 or 1295 => StorageProblemKinds.Full,
            19                => StorageProblemKinds.Denied,
            _                 => null,
        },
        // A quota's number differs between Linux and macOS.
        IOException { HResult: var errno } when errno == 28 || errno == (OperatingSystem.IsMacOS() ? 69 : 122) => StorageProblemKinds.Full,
        // A disk mounted read-only.
        IOException { HResult: 30 } => StorageProblemKinds.Denied,
        _                           => null,
    };
}
