using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tools;

/// Checks a shell call's typed fields against the command it records. Reading the command again is the only way to see a
/// write that its operations leave out.
static class ShellCallCheck {
    /// The argument each harness puts the command in, as <see cref="ToolCommandText"/> looks for it.
    static readonly string[] CommandArguments = ["cmd", "CommandLine", "command"];

    /// A command pointed at anywhere else, such as its description, would show text that never ran. One recorded under
    /// two names leaves it open which of them did.
    public static string? Input(ToolCallInfo call, ToolInputRef input) {
        if (input.Role != ToolTerms.Input.Command) return null;

        var commands = Commands(call.Arguments);
        return commands.Count == 0 || commands is [var only] && input.ArgumentPointer == ToolInputPointer.Of(only) ? null : "argument_pointer";
    }

    public static bool HasCommand(ToolCallInfo call) => Commands(call.Arguments).Count > 0;

    public static string? Operations(ToolCallInfo call) =>
        Commands(call.Arguments).Count == 1 && Read(call) is { } requested && requested.SequenceEqual(call.Operations) ? null : "operations";

    static IReadOnlyList<ToolOperation>? Read(ToolCallInfo call) {
        var invocation = call.Invocation;
        if (invocation.HasLanguage && !ShellCommands.IsPosixShell(invocation.Language)) return null;
        if (invocation.Inputs.Where(i => i.Role == ToolTerms.Input.Command).ToList() is not [var command]) return null;

        return ToolInputPointer.Resolve(call.Arguments, command.ArgumentPointer) switch {
            { KindCase: Value.KindOneofCase.StringValue } script => ShellCommandReader.Read(script.StringValue),
            { KindCase: Value.KindOneofCase.ListValue } argv     => argv.ListValue.Values.AsStrings() is { } words ? ShellCommandReader.Read(words) : null,
            _                                                    => null,
        };
    }

    static IReadOnlyList<string> Commands(Struct? arguments) => [.. CommandArguments.Where(name => arguments?.Fields.ContainsKey(name) == true)];
}
