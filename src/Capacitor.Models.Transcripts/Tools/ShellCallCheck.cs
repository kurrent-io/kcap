using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tools;

/// Checks a shell call's operations against the command its input names. Reading the command again is the only way to see
/// a write that they leave out.
static class ShellCallCheck {
    public static string? Operations(ToolCallInfo call) => Read(call) is { } requested && requested.SequenceEqual(call.Operations) ? null : "operations";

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
}
