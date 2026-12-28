namespace Capacitor.Cli.Ide;

/// <summary>What the viewer may do to the agent. An agent on this machine's daemon is the viewer's own.</summary>
internal sealed record AgentViewerRights(
    bool IsOwner, bool Reaches, bool AnswerQuestions, bool ApproveToolUse, bool SendWithoutApproval, bool HoldMessages);
