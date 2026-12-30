namespace Capacitor.Cli.Core.LocalIpc;

/// <summary>Asks for a running agent's commands by <paramref name="AgentId"/>, or for those an agent would have before it
/// starts, from <paramref name="Vendor"/>, <paramref name="Directory"/> and <paramref name="AccountId"/>.</summary>
/// <param name="Daemon">Which computer is asked, for a question the server passes on; a daemon ignores it.</param>
/// <param name="AccountDirectory">The account's store a resumed session recorded, which it resumes under.</param>
/// <param name="Expected">Names the list should hold: a list made before one was added is made again.</param>
public sealed record CommandsQueryDto(
    string? AgentId = null, string? Daemon = null, string? Vendor = null, string? Directory = null, string? AccountId = null,
    string? AccountDirectory = null, string[]? Expected = null);
