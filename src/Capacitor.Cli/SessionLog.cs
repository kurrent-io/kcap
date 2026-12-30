using Capacitor.Cli.Core;

namespace Capacitor.Cli;

/// <summary>
/// The log of a process working for a session with nobody at its console. Several can write one file: on Windows a
/// killed watcher's handle can outlive it into the start of the next one, and a session's end is logged beside its watcher.
/// </summary>
static class SessionLog {
    /// <summary>Sends the console's output to <c>logs/{name}.log</c>, or nowhere when it cannot be opened: a log never
    /// stops the work it describes.</summary>
    public static TextWriter Redirect(ConfigRoot config, string name) {
        var writer = Open(Path.Combine(config.Path("logs"), $"{name}.log"));
        Console.SetOut(writer);
        Console.SetError(writer);

        return writer;
    }

    public static TextWriter Open(string path) {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            return new StreamWriter(new SharedAppendStream(path)) { AutoFlush = true };
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return TextWriter.Null;
        }
    }
}
