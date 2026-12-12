namespace Capacitor.Cli.Core.LocalIpc;

/// The <see cref="PermissionResolvedDto.Source"/> values that mean the agent's own terminal answered the prompt.
public static class PermissionSettlementSources {
    /// The call ran, so the terminal allowed it: only a finished call's own notice settles under it.
    public const string ToolSettled = "tool_settled";

    /// A steered session's hook went away while it waited, which is how a terminal deny shows.
    public const string HookGone = "hook_gone";

    public static bool AnsweredAtTerminal(string? source) => source is ToolSettled or HookGone;
}
