using System.Security.Cryptography;
using System.Text;
using Capacitor.Cli.Core.Skills;

namespace Capacitor.Cli.Core.History;

/// <summary>Which configuration directories hold local history of a session. Kept beside the daemons' own state, which every
/// kcap on this machine shares whatever its configuration directory, so <c>kcap disable</c> finds what a process that has
/// since ended recorded under another one.</summary>
public sealed class HistoryWhereabouts(DaemonStore daemons) {
    const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    // No daemon's state directory: a name is reduced to characters that leave this one out.
    string Notes => Path.Combine(daemons.Directory, "+history");

    /// <summary>Says that <paramref name="config"/> holds, or is about to hold, history of the session.</summary>
    /// <exception cref="IOException">It could not be said.</exception>
    /// <exception cref="UnauthorizedAccessException">It could not be said.</exception>
    /// <exception cref="InvalidOperationException">Other users could read it.</exception>
    public void Note(string sessionId, ConfigRoot config) {
        var note = NoteOf(sessionId, config);
        if (File.Exists(note)) return;

        OwnerOnlyDirectory.CreateVerified(Notes);
        AtomicFile.Replace(note, FullPath(config), OwnerOnly, followLink: false);
    }

    /// <summary>Every directory noted for the session and not forgotten, there now or not.</summary>
    /// <exception cref="IOException">They cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">They cannot be read.</exception>
    public IReadOnlyList<string> Of(string sessionId) {
        if (!HistoryLocation.IsThere(Notes)) return [];

        List<string> directories = [];

        foreach (var note in Directory.GetFiles(Notes, $"{Hash(Session(sessionId))}-*")) {
            try {
                var directory = File.ReadAllText(note);

                // The name says whose note it is; a temporary file beside one has another.
                if (Path.GetFileName(note) == NameOf(sessionId, directory)) directories.Add(directory);
            } catch (FileNotFoundException) {
                // Another run forgot it.
            }
        }

        return directories;
    }

    /// <summary>For a session <paramref name="config"/> no longer holds anything of.</summary>
    /// <exception cref="IOException">The note is still there.</exception>
    /// <exception cref="UnauthorizedAccessException">The note is still there.</exception>
    public void Forget(string sessionId, ConfigRoot config) {
        if (HistoryLocation.IsThere(Notes)) File.Delete(NoteOf(sessionId, config));
    }

    public static bool IsSame(string directory, ConfigRoot config) => directory == FullPath(config);

    string NoteOf(string sessionId, ConfigRoot config) => Path.Combine(Notes, NameOf(sessionId, FullPath(config)));

    static string NameOf(string sessionId, string directory) => $"{Hash(Session(sessionId))}-{Hash(directory)}";

    static string FullPath(ConfigRoot config) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.Directory));

    static string Session(string sessionId) => SessionIds.Canonical(sessionId) ?? sessionId;

    static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
}
