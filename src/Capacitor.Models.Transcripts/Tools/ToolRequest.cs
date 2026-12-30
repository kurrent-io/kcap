using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tools;

/// What one call asks for, as a harness adapter reads it from the call's own name and arguments. A kind left null is a
/// call the adapter cannot classify, which is not the same as <see cref="AcpToolKind.Other"/>.
public sealed record ToolRequest(string? Kind, string? Via) {
    /// Who asked, when the harness says: an agent or the user.
    public string? Actor { get; init; }

    public string? Language { get; init; }

    public string? WorkingDirectory { get; init; }

    public ToolMcpEndpoint? Mcp { get; init; }

    public IReadOnlyList<ToolOperation> Operations { get; init; } = [];

    public IReadOnlyList<ToolInputRef> Inputs { get; init; } = [];

    /// The operations leave out something the call asked for.
    public bool Partial { get; init; }

    /// A call whose name says nothing of what it does or how, kept under the kind its projection gives it.
    public static ToolRequest Opaque(string kind) => new(kind, null);

    public static ToolRequest Native(string kind) => new(kind, ToolTerms.Via.Native);

    /// A harness's own tool, its kind taken from the operations; with none it has no target to show and keeps
    /// <paramref name="kind"/>.
    public static ToolRequest Native(string kind, params IReadOnlyList<ToolOperation?> operations) {
        var known = operations.OfType<ToolOperation>().ToList();
        return Native(KindOf(known) ?? kind) with { Operations = known, Partial = known.Count > 0 && known.Count < operations.Count };
    }

    /// A shell command the harness recorded as text. Only a command understood in full gets operations; any other
    /// stays the one `execute` it is.
    public static ToolRequest Shell(string command, string argument, string? workingDirectory = null) =>
        Shell(ShellCommandReader.Read(command), argument, workingDirectory);

    public static ToolRequest Shell(IReadOnlyList<string> argv, string argument, string? workingDirectory = null) =>
        Shell(ShellCommandReader.Read(argv), argument, workingDirectory);

    static ToolRequest Shell(IReadOnlyList<ToolOperation>? operations, string argument, string? workingDirectory) => new(
        operations is null ? AcpToolKind.Execute : KindOf(operations), ToolTerms.Via.Shell) {
        Operations       = operations ?? [],
        Inputs           = [Input(ToolTerms.Input.Command, argument)],
        WorkingDirectory = workingDirectory,
    };

    /// A patch in the `apply_patch` form, which asks for one change per file it names.
    public static ToolRequest Patch(string? patch, string argument) => Native(AcpToolKind.Edit, [.. PatchEnvelope.Read(patch) ?? []]) with {
        Inputs = patch is null ? [] : [Input(ToolTerms.Input.Patch, argument)],
    };

    /// A command for a shell this cannot read the language of.
    public static ToolRequest UnreadShell(string argument, string? workingDirectory = null) =>
        Shell((IReadOnlyList<ToolOperation>?)null, argument, workingDirectory);

    public static ToolRequest PowerShell(string argument, string? workingDirectory = null) =>
        UnreadShell(argument, workingDirectory) with { Language = "powershell" };

    public static ToolRequest Code(string? language, string argument) =>
        new(AcpToolKind.Execute, ToolTerms.Via.Code) { Language = language, Inputs = [Input(ToolTerms.Input.Code, argument)] };

    public static ToolRequest McpCall(ToolMcpEndpoint? endpoint) => new(AcpToolKind.Other, ToolTerms.Via.Mcp) { Mcp = endpoint };

    public static ToolInputRef Input(string role, params ReadOnlySpan<object> steps) => new() { Role = role, ArgumentPointer = ToolInputPointer.Of(steps) };

    /// The one kind the operations share, else the one <see cref="ToolFactCheck"/> takes for a mix; null when there are none.
    static string? KindOf(IReadOnlyList<ToolOperation> operations) =>
        operations.Count == 0 ? null
        : operations.All(o => o.ToolKind == operations[0].ToolKind) ? operations[0].ToolKind
        : operations.All(ToolOperations.IsChange) ? AcpToolKind.Edit
        : AcpToolKind.Execute;

    /// Writes the request onto the recorded call, whose name and arguments are left as they are. The event it belongs to
    /// still has to be fitted to <see cref="ToolBudget"/>.
    public void ApplyTo(ToolCallInfo call) {
        if (Kind is null) call.ClearToolKind();
        else call.ToolKind = Kind;

        call.Operations.AddRange(Operations);

        var invocation = new ToolInvocation();
        if (Via is not null) invocation.Via                           = Via;
        if (Actor is not null) invocation.Actor                       = Actor;
        if (Language is not null) invocation.Language                 = Language;
        if (WorkingDirectory is { Length: > 0 }) invocation.WorkingDirectory = WorkingDirectory;
        if (Mcp is not null) invocation.Mcp                           = Mcp;
        if (Partial) invocation.Partial                               = true;
        invocation.Inputs.AddRange(Inputs);

        if (invocation.CalculateSize() > 0) call.Invocation = invocation;
    }
}
