namespace Capacitor.Cli.Daemon.Services;

/// <summary>An <see cref="InputLog"/> as its file holds it</summary>
/// <param name="FirstLine">The first transcript line the session's current process can have written</param>
/// <param name="Suspended">Why stamping stopped, or null while it runs. An unfollowed log's file holds a reason too, for a
/// daemon that reads no <paramref name="Unfollowed"/></param>
/// <param name="Unfollowed">No recorder has asked about a line of the current process yet, and this daemon didn't claim
/// it. A file without it holds a claimed process's log</param>
/// <param name="Earlier">The processes before the current one that history has yet to read past, oldest first. A file without
/// it has none</param>
internal sealed record InputLogState(
    int FirstLine, int AcknowledgedThrough, long NextPosition, string? Suspended, DateTimeOffset? SuspendedAt,
    List<InputLogEntry>? Entries, bool Unfollowed,
    List<InputLogProcess>? Earlier,
    List<InputLogMatch>? Matches);
