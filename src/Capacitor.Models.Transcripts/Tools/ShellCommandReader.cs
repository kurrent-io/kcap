using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tools;

/// Reads what a shell command asks for, in order: the files it reads, what it searches, what it writes. It answers only
/// for a command it understands in full, options included, and gives nothing for any other: one uncertain word can hide
/// a write, so a guess here would show a change as a read.
public static class ShellCommandReader {
    /// A shell given the script of a shell.
    const int MaxWrappers = 2;

    /// Null when the command is not understood in full. The order is the request's, and says nothing about which part
    /// ran or finished first.
    public static IReadOnlyList<ToolOperation>? Read(string script) => Read(script, 0);

    /// The same for an argument vector, whose words no shell splits or expands.
    public static IReadOnlyList<ToolOperation>? Read(IReadOnlyList<string> argv) => Read([.. argv], 0);

    static IReadOnlyList<ToolOperation>? Read(string[] argv, int wrappers) =>
        argv.Length == 0 ? null
        : Script(argv) is { } script ? wrappers < MaxWrappers ? Read(script, wrappers + 1) : null
        : Pipeline([argv]);

    static IReadOnlyList<ToolOperation>? Read(string script, int wrappers) {
        if (ShellSyntax.Parse(script) is not { } statements) return null;
        if (statements is [[var only]]) return Read(only, wrappers);

        var operations = new List<ToolOperation>();
        foreach (var statement in statements) {
            if (Pipeline(statement) is not { } requested) return null;
            // A later statement runs whatever the one before it did, so only reads can be listed side by side.
            if (statements.Count > 1 && requested.Any(o => o.TargetCase == ToolOperation.TargetOneofCase.FileChange)) return null;

            operations.AddRange(requested);
        }

        return operations;
    }

    /// The script of `bash -lc '…'` and the like, when that is the whole command.
    static string? Script(string[] words) =>
        words is [var shell, "-c" or "-lc", var script] && ShellCommands.NameOf(shell) is { } name && ShellCommands.IsPosixShell(name) ? script : null;

    static IReadOnlyList<ToolOperation>? Pipeline(IReadOnlyList<string[]> commands) {
        if (ShellCommands.Source(commands[0]) is not { } first) return null;

        var operations = new List<ToolOperation>(first);
        foreach (var command in commands.Skip(1)) {
            if (ShellCommands.Filter(command, upstream: operations) is not { } next) return null;
            operations.AddRange(next);
        }

        return operations;
    }
}
