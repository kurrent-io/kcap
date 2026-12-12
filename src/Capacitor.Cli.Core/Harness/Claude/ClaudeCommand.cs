namespace Capacitor.Cli.Core.Harness.Claude;

/// <summary>One slash command a Claude harness lists, with what the picker shows and how Claude matches it.</summary>
/// <param name="BuiltIn">Claude marks a command it ships as built in; a skill, plugin or custom command carries no mark.
/// A Claude that predates the mark lists every command without it.</param>
public sealed record ClaudeCommand(HostedAgentCommand Listed, IReadOnlyList<string> Aliases, bool BuiltIn) {
    public bool Answers(string name) =>
        string.Equals(Listed.Name, name, StringComparison.Ordinal) || Aliases.Contains(name, StringComparer.Ordinal);
}
