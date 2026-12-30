using System.Collections.Frozen;

namespace Capacitor.Cli.Core.Harness.Claude;

/// <summary>One slash command a Claude harness lists, with what the picker shows and how Claude matches it.</summary>
/// <param name="BuiltIn">Claude marks a command it ships as built in; a skill, plugin or custom command carries no mark.
/// A Claude that predates the mark lists every command without it.</param>
public sealed record ClaudeCommand(HostedAgentCommand Listed, IReadOnlyList<string> Aliases, bool BuiltIn) {
    /// <summary>The built-ins seen to write their transcript row and open no panel when pasted into a hosted agent.</summary>
    static readonly FrozenSet<string> PastedBuiltIns = FrozenSet.Create(StringComparer.Ordinal, "compact", "context");

    /// <summary>A built-in a hosted agent takes only from its own terminal, so a message holding it is refused.</summary>
    public bool TerminalOnly => BuiltIn && !PastedBuiltIns.Contains(Listed.Name);

    public bool Answers(string name) =>
        string.Equals(Listed.Name, name, StringComparison.Ordinal) || Aliases.Contains(name, StringComparer.Ordinal);

    /// <summary>What a picker offers: the commands a message to a hosted agent can run.</summary>
    public static HostedAgentCommand[] TakenFromComposer(IReadOnlyList<ClaudeCommand> commands) =>
        [.. commands.Where(command => !command.TerminalOnly).Select(command => command.Listed)];
}
