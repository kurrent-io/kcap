namespace Capacitor.Cli.Daemon.Services;

/// <summary>The body of <c>POST /interrupted</c>: what the mod made of an interrupt its poll carried, <c>aborted</c> or
/// <c>no_turn</c>.</summary>
internal sealed record SteeringInterruptedRequest(string? AgentId, string? ProcessKey, string? Outcome) {
    public const string Aborted = "aborted", NoTurn = "no_turn";
}
