namespace Capacitor.Cli.Core.Mcp;

/// <summary>An entry an agent's config has under a name kcap registers, or did, whoever wrote it.</summary>
/// <param name="CommandLine">The command, then its arguments; what is no string reads as empty.</param>
/// <param name="Enabled">False when the agent's own setting turns it off.</param>
public sealed record ConfiguredKcapServer(string Name, IReadOnlyList<string> CommandLine, bool Enabled) {
    public string Command => CommandLine[0];

    /// <summary>The one toolset it has when it starts kcap by the command of a single toolset, null otherwise.</summary>
    public string? OldToolset => KcapBinaryCommand.IsKcap(Command) ? KcapMcpReplacements.OldToolset(Name, [.. CommandLine.Skip(1)]) : null;
}
