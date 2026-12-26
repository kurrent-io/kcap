namespace Capacitor.Models.Transcripts;

/// The name each payload is persisted under. The server pins these against its type map.
public static class CanonicalEventTypes {
    public const string UserMessageReceived         = "UserMessageReceived";
    public const string AssistantTextGenerated      = "AssistantTextGenerated";
    public const string AssistantThinkingGenerated  = "AssistantThinkingGenerated";
    public const string AssistantToolCallsGenerated = "AssistantToolCallsGenerated";
    public const string ToolResultReceived          = "ToolResultReceived";
    public const string SessionStarted              = "SessionStarted";
    public const string UsageApplied                = "UsageApplied";
    public const string SubagentCompleted           = "SubagentCompleted";
    public const string SubagentStarted             = "SubagentStarted";
    public const string ContextCompacted            = "ContextCompacted";
    public const string UserMessageRetracted        = "UserMessageRetracted";
    public const string CodexUsageBackfilled        = "CodexUsageBackfilled";
    public const string KiroUsageBackfilled         = "KiroUsageBackfilled";
    public const string MuseUsageBackfilled         = "MuseUsageBackfilled";
    public const string InterruptIssued             = "InterruptIssued";
    public const string AntigravityUsageBackfilled  = "AntigravityUsageBackfilled";
    public const string CopilotUsageBackfilled      = "CopilotUsageBackfilled";
    public const string CopilotSessionMetrics       = "CopilotSessionMetrics";
    public const string ToolProgressReported        = "ToolProgressReported";
    public const string ToolResultAmended           = "ToolResultAmended";
    public const string InterruptResolved           = "InterruptResolved";

    public static string Of(object payload) => payload switch {
        Kurrent.Agent.Schema.Events.UserMessageReceived         => UserMessageReceived,
        Kurrent.Agent.Schema.Events.AssistantTextGenerated      => AssistantTextGenerated,
        Kurrent.Agent.Schema.Events.AssistantThinkingGenerated  => AssistantThinkingGenerated,
        Kurrent.Agent.Schema.Events.AssistantToolCallsGenerated => AssistantToolCallsGenerated,
        Kurrent.Agent.Schema.Events.ToolResultReceived          => ToolResultReceived,
        Kurrent.Agent.Schema.Events.SessionStarted              => SessionStarted,
        Kurrent.Agent.Schema.Events.ToolProgressReported        => ToolProgressReported,
        Kurrent.Agent.Schema.Events.ToolResultAmended           => ToolResultAmended,
        Transcripts.UsageApplied or Kurrent.Agent.Schema.Events.UsageApplied => UsageApplied,
        Kurrent.Agent.Schema.Events.SubagentCompleted           => SubagentCompleted,
        Kurrent.Agent.Schema.Events.SubagentStarted             => SubagentStarted,
        ContextCompactedEvent                                   => ContextCompacted,
        UserMessageRetractedEvent                               => UserMessageRetracted,
        Harness.Codex.CodexUsageBackfilledEvent                 => CodexUsageBackfilled,
        Harness.Kiro.KiroUsageBackfill                          => KiroUsageBackfilled,
        Harness.Muse.MuseUsageBackfill                          => MuseUsageBackfilled,
        Kurrent.Agent.Schema.Events.InterruptIssued             => InterruptIssued,
        Kurrent.Agent.Schema.Events.InterruptResolved           => InterruptResolved,
        Harness.Antigravity.AntigravityUsageBackfill            => AntigravityUsageBackfilled,
        Harness.Copilot.CopilotUsageBackfill                    => CopilotUsageBackfilled,
        Harness.Copilot.CopilotSessionMetrics                   => CopilotSessionMetrics,
        _ => throw new ArgumentException($"No canonical event type for {payload.GetType().Name}", nameof(payload)),
    };
}
