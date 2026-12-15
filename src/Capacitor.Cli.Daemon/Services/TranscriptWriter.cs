using System.Threading.Channels;
using Capacitor.Cli.Core;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// Writes a hosted runtime's transcript envelopes to its channel and its journal as one unit, so the journal keeps
/// the channel's order when two threads write at once.
/// </summary>
internal sealed class TranscriptWriter(ChannelWriter<AcpEventEnvelope> channel, TranscriptJournal? journal, ILogger logger, string runtime) {
    readonly Lock _lock = new();

    /// <summary>
    /// Advances <paramref name="activity"/> before the write, so a reader woken by it never sees activity the clock
    /// has not recorded; pass null for an envelope the daemon wrote about the agent. False once the channel is
    /// completed, which is the ordinary shape of teardown.
    /// </summary>
    public bool Write(AcpEventEnvelope env, AgentActivityClock? activity) {
        activity?.Advance();

        // Redacted before admission and outside the lock, so the journal records exactly what the channel
        // accepted and no redaction runs while another writer waits. Ephemerals are never journaled.
        var recorded = journal is null || env.Ephemeral ? (AcpEventEnvelope?)null : AcpEnvelopeRedaction.Redact(env);

        lock (_lock) {
            if (channel.TryWrite(env)) {
                if (recorded is { } redacted) journal?.Record(redacted);
                return true;
            }
        }

        logger.LogDebug("{Runtime}: dropped a transcript envelope after the transcript closed.", runtime);
        return false;
    }
}
