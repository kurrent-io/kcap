using Capacitor.Cli.Core;

namespace Capacitor.Cli.Daemon.Acp;

/// <summary>
/// Turns the running token total a vendor reports on each <c>session/prompt</c> response into the turn's own
/// usage, which is what the server adds up. The total belongs to the vendor's process: a relaunched one starts
/// from zero even after <c>session/load</c>, so a new connection starts a new total.
/// </summary>
internal sealed class AcpRunningUsageTotal {
    AcpConnection?    _connection;
    AcpEventEnvelope? _previous;

    public AcpEventEnvelope TakeTurn(AcpConnection connection, AcpEventEnvelope total) {
        var last = ReferenceEquals(_connection, connection) ? _previous : null;
        (_connection, _previous) = (connection, total);

        return last is not { } previous
            ? total
            : total with {
                UsageInputTokens           = total.UsageInputTokens           - (previous.UsageInputTokens           ?? 0),
                UsageCachedInputTokens     = total.UsageCachedInputTokens     - (previous.UsageCachedInputTokens     ?? 0),
                UsageCacheWriteInputTokens = total.UsageCacheWriteInputTokens - (previous.UsageCacheWriteInputTokens ?? 0),
                UsageOutputTokens          = total.UsageOutputTokens          - (previous.UsageOutputTokens          ?? 0),
                UsageReasoningTokens       = total.UsageReasoningTokens       - (previous.UsageReasoningTokens       ?? 0)
            };
    }
}
