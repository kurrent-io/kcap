using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.MistralVibe;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Recording.Harness.MistralVibe;
using Capacitor.Models.Transcripts.Harness.MistralVibe;

namespace Capacitor.Cli.Daemon.Harness.MistralVibe;

/// <summary>How a hosted Vibe agent's shell command ended. <c>vibe-acp</c> reports every command that ran as completed and
/// leaves its exit code out, while its own store holds the code before that report goes out.</summary>
static class MistralVibeCommandOutcome {
    public static AcpFailedCommandReader For(UserHome home) {
        var unifiedDir = MistralVibeHarness.FromEnvironment(home).Paths.UnifiedDir;

        return (sessionId, toolCallId) => Failed(unifiedDir, sessionId, toolCallId);
    }

    public static bool Failed(string unifiedDir, string sessionId, string toolCallId) =>
        Guid.TryParse(sessionId, out _)
     && MistralVibeUnifiedStore.LatestEntry(Path.Combine(unifiedDir, sessionId), toolCallId) is { } entry
     && MistralVibeTranscriptEvents.EffectFailed(entry);
}
