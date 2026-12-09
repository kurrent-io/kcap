using Capacitor.Cli.Core.Harness;

namespace Capacitor.Cli;

/// <summary>
/// The SessionStart "wake-ups" nudge for a hosted agent. Harnesses that defer MCP tools show the agent
/// only <c>schedule_wakeup</c>'s name, so the description that says when to use it is never read; this
/// block is what makes an agent reach for it instead of sleeping, polling or promising to check back.
/// </summary>
static class WakeUpsNudgeEmitter {
    public const string Text =
        "## Wake-ups\n" +
        "You are a hosted agent: you keep running between turns, but you act only when input arrives. " +
        "When your next step depends on something that finishes later — CI or reviewers after a push, a deploy, a long build, a colleague's answer — " +
        "call `schedule_wakeup` (kcap-flows) with a prompt naming what to check, then end your turn. " +
        "Never sleep, poll in a loop, or end with \"I'll check back\": nothing brings you back unless you schedule it. " +
        "When it fires and the thing is still not done, schedule another. " +
        "If `schedule_wakeup` refuses, say what is pending and stop.";

    /// <summary>Only a hosted agent that is not a flow participant can be woken, and a one-shot run
    /// exits before anything could wake it; every other session gets nothing.</summary>
    public static string? Resolve(HarnessId harness, HarnessRegistry harnesses, SessionStartAudience audience,
                                  string? codexConfigPath = null) {
        if (!audience.IsHosted || audience.IsFlowParticipant || audience.IsHeadless) return null;
        return McpServerNudgeAvailability.IsRegisteredFor(harness, harnesses, "kcap-flows", codexConfigPath, audience) ? Text : null;
    }
}
