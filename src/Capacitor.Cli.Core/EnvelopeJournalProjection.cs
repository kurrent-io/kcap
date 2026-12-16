using System.Globalization;

namespace Capacitor.Cli.Core;

/// Reads the daemon's ACP envelope journal, one envelope per line. A session's agents share one journal, each
/// subagent's envelopes carrying its id, so a projection shows one agent of it: the main one when no id is given.
public sealed class EnvelopeJournalProjection(string? agentId = null) : IChatTranscriptProjection {
    sealed class StatelessContext : TranscriptContext;

    public TranscriptContext CreateContext(string sessionId, string? agentId) => new StatelessContext();

    public IReadOnlyList<AcpEventEnvelope> Project(string line, int lineNumber, DateTimeOffset receivedAt, TranscriptContext context) =>
        Shown(Read(line));

    IReadOnlyList<AcpEventEnvelope> Shown(AcpEventEnvelope envelope) => envelope.AgentId == agentId ? [envelope] : [];

    static AcpEventEnvelope Read(string line) =>
        EnvelopeJournalFormat.TryRead(line, out var envelope)
            ? envelope
            // No line number in the message: the reader logs one failure per distinct message, so a
            // per-line message would log a corrupt journal once per line.
            : throw new FormatException($"not a v{EnvelopeJournalFormat.SupportedContractVersion} envelope");

    /// The runtime journals its subagents' start and end as it sees them, the records the server writes the same rows
    /// from. The main agent's view holds the rows of them all, whichever agent started them.
    public ChatProjectionResult ProjectWithInputs(string line, int lineNumber, DateTimeOffset receivedAt, TranscriptContext context) {
        var envelope = Read(line);
        var shown    = Shown(envelope);
        return new(shown,
            [.. shown.Where(e => e is { Kind: AcpEventKind.UserMessage, Text: not null }).Select(e => e.Text!)],
            agentId is null ? [.. Runs(envelope, receivedAt)] : []);
    }

    static IEnumerable<RunSignal> Runs(AcpEventEnvelope envelope, DateTimeOffset receivedAt) => envelope switch {
        { Kind: AcpEventKind.SubagentStarted, AgentId: { Length: > 0 } agentId } =>
            TranscriptChat.SubagentStart(agentId, envelope.AgentType, At(envelope, receivedAt), rules: null),
        { Kind: AcpEventKind.SubagentCompleted, AgentId: { Length: > 0 } agentId } =>
            [new RunSignal.Finished(null, agentId, null, At(envelope, receivedAt))],
        // The daemon heads the journal each time it starts a vendor process for the session.
        { Kind: AcpEventKind.SessionStarted } => [new RunSignal.Restarted(At(envelope, receivedAt))],
        _ => [],
    };

    static DateTimeOffset At(AcpEventEnvelope envelope, DateTimeOffset receivedAt) =>
        envelope.TimestampIso is { } iso && DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at : receivedAt;
}
