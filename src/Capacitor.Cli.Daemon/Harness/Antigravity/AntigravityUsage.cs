using Capacitor.Cli.Core;

namespace Capacitor.Cli.Daemon.Harness.Antigravity;

/// <summary>One Antigravity generation's usage, on either route. Both report input without the cached reads, so the
/// context the generation filled and the gross input the server prices add them back; thinking is part of output.</summary>
internal static class AntigravityUsage {
    internal static IEnumerable<AcpEventEnvelope> Envelopes(string? model, long input, long cacheRead, long output, long thinking) {
        yield return Context(model, input, cacheRead);

        if (Tokens(model, input, cacheRead, output, thinking) is { } tokens) yield return tokens;
    }

    internal static AcpEventEnvelope Context(string? model, long input, long cacheRead) =>
        new(Kind: AcpEventKind.Usage, Model: model, ContextUsedTokens: input + cacheRead);

    /// <summary>Null without a model: the server counts no tokens without one.</summary>
    internal static AcpEventEnvelope? Tokens(string? model, long input, long cacheRead, long output, long thinking) =>
        string.IsNullOrEmpty(model)
            ? null
            : new AcpEventEnvelope(
                Kind:                   AcpEventKind.TokenUsage,
                Model:                  model,
                UsageInputTokens:       input + cacheRead,
                UsageCachedInputTokens: cacheRead,
                UsageOutputTokens:      output,
                UsageReasoningTokens:   thinking);
}
