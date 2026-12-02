using Capacitor.Cli.Core.Handoff;
using System.Text.Json.Serialization;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Core.Resume;

public sealed record ResumeLaunchDescriptor(
    string? Prompt,
    string? Model,
    string? Effort,
    string RepoPath,
    string WorktreePath,
    [property: JsonConverter(typeof(LedgerWorkLocationConverter))] WorkLocation Work,
    string? GitRelativeCwd,
    string? SandboxPolicy,
    string? ApprovalPolicy,
    string? PermissionPreset,
    string? McpConfigPath,
    string? Title,
    bool IsPrivate,
    string Origin,
    string? RequesterUserId,
    string? RequesterDisplay,
    string? ConsentSource,
    string? ConsentAt,
    string? FlowRunId,
    string? FlowRole,
    string? WorktreeBranch = null,
    bool? WorktreeIsStandalone = null,
    string? WorktreeSourceRepo = null,
    string? PermissionMode = null,
    // A ledger entry without the field reads as null, and resume treats it as derived.
    bool? TitleDerived = null,
    int? InactivityBoundSeconds = null,
    string? AccountDirectory = null,
    string? AccountId = null,
    // A ledger entry without the field reads as null: a launch into a repository.
    bool? ScratchWorkspace = null,
    // Null for an entry written before the field, which owned its branch.
    bool? WorktreeOwnsBranch = null,
    string? ApprovalsReviewer = null,
    string? AccountLabel = null,
    // The ended session a hand-off successor takes over; null in an entry written without it, which has none to finish.
    HandoffSourceContext? HandoffSource = null,
    // The reserved context server's tools; null in an entry written without it, which had no server.
    string[]? ContextTools = null,
    // A GroupChats.AgentPostures token; null in an entry written without it, which ran at write.
    string? Posture = null
);
