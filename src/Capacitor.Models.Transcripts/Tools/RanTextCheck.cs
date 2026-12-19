using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tools;

/// Checks that what a call says it ran is the text that did: a reader shows its inputs in place of the arguments.
static class RanTextCheck {
    /// The argument each harness puts the command in, as <see cref="ToolCommandText"/> looks for it.
    static readonly string[] CommandArguments = ["cmd", "CommandLine", "command"];

    static readonly string[] ScriptArguments = ["input", "code"];

    /// Text pointed at anywhere else, such as a description, never ran. A call recorded under two names leaves it open
    /// which of them did.
    public static string? Input(ToolCallInfo call, ToolInputRef input) =>
        !Ran(call) || !IsRan(input) || IsWhole(call, input) ? null : "argument_pointer";

    /// Whether the inputs leave the text out.
    public static bool IsHidden(ToolCallInfo call) =>
        Ran(call) && !call.Invocation.Inputs.Any(IsRan) && (call.Invocation.Via == ToolTerms.Via.Code || Arguments(call).Count > 0);

    static bool IsWhole(ToolCallInfo call, ToolInputRef input) => Arguments(call) is [var only] && input.ArgumentPointer == ToolInputPointer.Of(only);

    static bool Ran(ToolCallInfo call) => call.Invocation.Via is ToolTerms.Via.Shell or ToolTerms.Via.Code;

    static bool IsRan(ToolInputRef input) => input.Role is ToolTerms.Input.Command or ToolTerms.Input.Code;

    static IReadOnlyList<string> Arguments(ToolCallInfo call) =>
        [.. (call.Invocation.Via == ToolTerms.Via.Code ? ScriptArguments : CommandArguments).Where(name => call.Arguments?.Fields.ContainsKey(name) == true)];
}
