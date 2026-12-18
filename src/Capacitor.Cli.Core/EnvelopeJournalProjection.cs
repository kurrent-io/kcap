using System.Globalization;

namespace Capacitor.Cli.Core;

/// Reads the daemon's ACP envelope journal, one envelope per line. A session's agents share one journal, each
/// subagent's envelopes carrying its id, so a projection shows one agent of it: the main one when no id is given.
public sealed class EnvelopeJournalProjection(string? shownAgentId = null) : IChatTranscriptProjection {
    sealed class JournalContext : TranscriptContext {
        public HashSet<string> WithRows { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Running  { get; } = new(StringComparer.Ordinal);
    }

    public TranscriptContext CreateContext(string sessionId, string? agentId) => new JournalContext();

    public IReadOnlyList<AcpEventEnvelope> Project(string line, int lineNumber, DateTimeOffset receivedAt, TranscriptContext context) =>
        Shown(Read(line));

    IReadOnlyList<AcpEventEnvelope> Shown(AcpEventEnvelope envelope) => envelope.AgentId == shownAgentId ? [envelope] : [];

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
            shownAgentId is null ? Runs(envelope, At(envelope, receivedAt), (JournalContext)context) : []);
    }

    static IReadOnlyList<RunSignal> Runs(AcpEventEnvelope envelope, DateTimeOffset at, JournalContext context) {
        // The daemon heads the journal each time it starts a vendor process for the session.
        if (envelope.Kind == AcpEventKind.SessionStarted) {
            context.Running.Clear();
            return [new RunSignal.Restarted(at)];
        }

        if (envelope.AgentId is not { Length: > 0 } agentId) return [];

        // The daemon drops journal lines rather than wait for a slow disk. What a subagent did is reached only through its
        // row, so without a start the first line about it starts the row.
        IReadOnlyList<RunSignal> start = [];
        if (context.WithRows.Add(agentId) || envelope.Kind == AcpEventKind.SubagentStarted) {
            start = TranscriptChat.SubagentStart(agentId, envelope.AgentType, at, rules: null);
            // A subagent has one run at a time, so the finish of one still open here was lost.
            if (!context.Running.Add(agentId)) start = [new RunSignal.Finished(null, agentId, null, at), .. start];
        }

        if (envelope.Kind != AcpEventKind.SubagentCompleted) return start;

        // With no run open, this run's start was lost, and the row its finish would end is an earlier run's.
        return context.Running.Remove(agentId)
            ? [.. start, new RunSignal.Finished(null, agentId, Outcome(envelope.EndReason), at)]
            : [];
    }

    static RunOutcome? Outcome(string? endReason) => endReason switch {
        SubagentEndReason.Interrupted => RunOutcome.Stopped,
        SubagentEndReason.Failed      => RunOutcome.Failed,
        _                             => null,
    };

    static DateTimeOffset At(AcpEventEnvelope envelope, DateTimeOffset receivedAt) =>
        envelope.TimestampIso is { } iso && DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at : receivedAt;
}
