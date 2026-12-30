namespace Capacitor.Cli.Daemon.Services;

/// <summary>A process that was replaced before every reader had its rows, as an <see cref="InputLog"/> keeps it</summary>
/// <param name="EndLine">The first line it didn't write</param>
/// <param name="Suspended">Why its rows can't be placed, or null while they can</param>
/// <param name="Entries">Its messages whose rows have yet to be read</param>
internal sealed record InputLogProcess(int FirstLine, int EndLine, string? Suspended, List<InputLogEntry>? Entries);
