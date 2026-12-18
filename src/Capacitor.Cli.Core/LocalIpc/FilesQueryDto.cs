namespace Capacitor.Cli.Core.LocalIpc;

/// <summary>Searches the folder of a running agent, by <paramref name="AgentId"/>, or <paramref name="Directory"/>, where
/// one would start.</summary>
/// <param name="Daemon">Which computer is asked, for a question the server passes on; a daemon ignores it.</param>
/// <param name="Outside">Whether the query can name a folder outside the agent's. The server sets it for the person
/// asking, and a question asked on the daemon's own computer always can.</param>
public sealed record FilesQueryDto(
    string Query, string? AgentId = null, string? Daemon = null, string? Directory = null, bool Outside = false);
