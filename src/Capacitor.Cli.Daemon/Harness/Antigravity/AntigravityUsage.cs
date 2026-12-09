using Capacitor.Cli.Core;

namespace Capacitor.Cli.Daemon.Harness.Antigravity;

/// <summary>One Antigravity generation's usage, on either route. Both report input without the cached reads, so the
/// context the generation filled and the gross input the server prices add them back; thinking is part of output.</summary>
internal static class AntigravityUsage {
    internal static IEnumerable<AcpEventEnvelope> Envelopes(string? model, long input, long cacheRead, long output, long thinking) {
        var gross = input + cacheRead;

        yield return new AcpEventEnvelope(Kind: AcpEventKind.Usage, Model: model, ContextUsedTokens: gross);

        // The server counts no tokens without a model, and agy's stream names none for a launch on its default.
        if (string.IsNullOrEmpty(model)) yield break;

        yield return new AcpEventEnvelope(
            Kind:                   AcpEventKind.TokenUsage,
            Model:                  model,
            UsageInputTokens:       gross,
            UsageCachedInputTokens: cacheRead,
            UsageOutputTokens:      output,
            UsageReasoningTokens:   thinking);
    }
}
