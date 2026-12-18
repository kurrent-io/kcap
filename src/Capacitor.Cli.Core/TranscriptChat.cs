using System.Text.Json;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Models.Transcripts.UserMessages;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Cli.Core;

/// A vendor's say over how its stored events read in the chat: drop one, or rewrite the envelope.
public interface IChatDisplayRules {
    /// Puts back onto a stored event's payload what the server keeps beside it rather than in it, before the
    /// payload is projected: the session-detail read's `vendors` block, or the live tail's event metadata.
    /// A server that sends neither leaves the payload as stored.
    void RestoreServerFacts(object payload, JsonElement? vendors, string? metadata) { }

    /// <param name="scheduled">What the session scheduled for itself before this event, when the caller tracks it.</param>
    AcpEventEnvelope? Filter(CanonicalEvent evt, AcpEventEnvelope envelope, ScheduledPrompts? scheduled = null);

    /// Most receipts are visible user turns. Vendors may also record hidden command receipts;
    /// injected prompts and background notifications must never acknowledge submitted input.
    /// <param name="scheduled">The same schedule Filter judged the event against.</param>
    string? SubmittedInput(CanonicalEvent evt, AcpEventEnvelope raw, AcpEventEnvelope? displayed, ScheduledPrompts? scheduled = null) =>
        displayed is { Kind: AcpEventKind.UserMessage } user ? user.Text : null;

    /// Possible literal user text before ambiguous wrapper cleanup. These are not receipts until
    /// the caller proves a matching send; trusted meta, sidechain and peer records must yield none.
    IReadOnlyList<string> LiteralInputs(CanonicalEvent evt, AcpEventEnvelope raw) => [];

    /// Subagent facts read off the raw envelope, whatever Filter decides for it.
    IReadOnlyList<RunSignal> Runs(CanonicalEvent evt, AcpEventEnvelope raw) => [];

    /// True when the server's record of a session start means the vendor's process came back onto it.
    bool IsRestart(SessionStarted started) => false;

    /// True when the vendor's own records start its subagent rows, so a start record only names one of them.
    bool StartsSubagentRows => false;
}

/// The chat's view of a transcript: the leaf projection, the envelope mapping, one vendor's rules.
public sealed class TranscriptChatProjection(ITranscriptProjection projection, IChatDisplayRules rules) : IChatTranscriptProjection {
    public TranscriptContext CreateContext(string sessionId, string? agentId) => new ChatContext(projection.CreateContext(sessionId, agentId));

    public IReadOnlyList<AcpEventEnvelope> Project(string line, int lineNumber, DateTimeOffset receivedAt, TranscriptContext context) =>
        ProjectWithInputs(line, lineNumber, receivedAt, context).Envelopes;

    public ChatProjectionResult ProjectWithInputs(string line, int lineNumber, DateTimeOffset receivedAt, TranscriptContext context) {
        var chat = context as ChatContext;
        var result = projection.Project(line, lineNumber, receivedAt, chat?.Inner ?? context);
        if (result.RestartedAt is { } restartedAt) return new([], [], [new RunSignal.Restarted(restartedAt)]);
        if (result.Events.Count == 0) return new([], [], []);
        return ChatProjectionResult.Combine(result.Events.Select(evt => TranscriptChat.Project(evt, rules, chat?.Scheduled)).ToArray());
    }

    /// The leaf's context, and what the chat keeps across lines of one transcript.
    sealed class ChatContext(TranscriptContext inner) : TranscriptContext {
        public TranscriptContext Inner { get; } = inner;
        public ScheduledPrompts Scheduled { get; } = new();

        public override void BeginBatch() => Inner.BeginBatch();
    }
}

/// The one registration site in Core: a vendor's chat rules live under Harness/&lt;Vendor&gt;/ and
/// are paired with the leaf's projection here, nowhere else.
public static class TranscriptChat {
    public static readonly IChatTranscriptProjection Journal = new EnvelopeJournalProjection();

    /// One subagent's part of the journal its session's agents share.
    public static IChatTranscriptProjection SubagentJournal(string agentId) => new EnvelopeJournalProjection(agentId);

    public static TranscriptChatProjection? For(string vendor) =>
        TranscriptProjection.For(vendor) is { } projection && RulesFor(vendor) is { } rules
            ? new TranscriptChatProjection(projection, rules)
            : null;

    /// The chat's view of one subagent's own transcript, in which nothing is hidden for being a sidechain.
    public static TranscriptChatProjection? ForSubagent(string vendor) =>
        TranscriptProjection.For(vendor) is { } projection && SubagentRulesFor(vendor) is { } rules
            ? new TranscriptChatProjection(projection, rules)
            : null;

    public static IChatDisplayRules? SubagentRulesFor(string vendor) => vendor.ToLowerInvariant() switch {
        "claude" => ClaudeChatRules.Subagent,
        "codex"  => CodexChatRules.Subagent,
        _        => RulesFor(vendor),
    };

    public static IChatDisplayRules? RulesFor(string vendor) => vendor.ToLowerInvariant() switch {
        "claude" => ClaudeChatRules.Instance,
        "codex"  => CodexChatRules.Instance,
        _        => null,
    };

    /// The rows for one canonical event, wherever it came from: the envelope mapping, then the
    /// vendor's rules when it has any. Without rules every envelope shows, and a visible user
    /// message is the submitted input.
    /// <param name="scheduled">The session's scheduled prompts, fed every event in stream order; one
    /// instance per transcript.</param>
    public static ChatProjectionResult Project(CanonicalEvent evt, IChatDisplayRules? rules, ScheduledPrompts? scheduled = null) {
        var result = ProjectEvent(evt, rules, scheduled);
        scheduled?.Observe(evt.Payload);
        return result;
    }

    static ChatProjectionResult ProjectEvent(CanonicalEvent evt, IChatDisplayRules? rules, ScheduledPrompts? scheduled) {
        // Written by the server from the vendor's subagent-stop hook. Where start records start the rows,
        // a stop ends the run its start began; where the transcript starts them, it names no run.
        if (evt.Payload is SubagentCompleted { AgentId.Length: > 0 } completed)
            return new([], [], [rules?.StartsSubagentRows == true
                ? new RunSignal.Stopped(completed.AgentId, evt.Timestamp)
                : new RunSignal.Finished(null, completed.AgentId, null, evt.Timestamp)]);
        // Written from the subagent-start hook, which names the agent but not its call.
        if (evt.Payload is SubagentStarted started)
            return new([], [], started.AgentId is { Length: > 0 } agentId ? SubagentStart(agentId, started.AgentType, evt.Timestamp, rules) : []);
        if (evt.Payload is SessionStarted session && rules?.IsRestart(session) == true)
            return new([], [], [new RunSignal.Restarted(evt.Timestamp)]);
        var envelopes = TranscriptEnvelopes.From(evt);
        if (envelopes.Count == 0) return new([], [], []);
        var parts = new List<ChatProjectionResult>(envelopes.Count);
        foreach (var envelope in envelopes) {
            var kept = rules is null ? envelope : rules.Filter(evt, envelope, scheduled);
            // The server's record of a send the agent never received cannot acknowledge that send.
            var undelivered = envelope.ToolKind == ChatDisplayKind.Undelivered;
            var text = undelivered ? null : rules is null
                ? kept is { Kind: AcpEventKind.UserMessage } user ? user.Text : null
                : rules.SubmittedInput(evt, envelope, kept, scheduled);
            var literal = envelope.Kind == AcpEventKind.UserMessage && !undelivered ? rules?.LiteralInputs(evt, envelope) ?? [] : [];
            if (kept == envelope && literal.All(candidate => candidate == envelope.Text)) literal = [];
            parts.Add(new(AskOnly(kept) is { } visible ? [visible] : [], text is { Length: > 0 } ? [text] : [], rules?.Runs(evt, envelope) ?? []) {
                OriginalInput = literal.Count > 0 ? envelope : null,
                LiteralInputs = literal,
            });
        }
        return ChatProjectionResult.Combine(parts);
    }

    // A user row shows the ask inside any envelope, as the web does; the submitted input keeps the full text it matches.
    static AcpEventEnvelope? AskOnly(AcpEventEnvelope? kept) =>
        kept is { Kind: AcpEventKind.UserMessage, Text: { } shown } row && UserPromptDisplay.AskText(shown) is var ask && !ReferenceEquals(ask, shown)
            ? ask.Length == 0 ? null : row with { Text = ask }
            : kept;

    /// A subagent's start record. Where the vendor's own records start no row, it starts one keyed by the agent, so the
    /// agent's completion finds it; otherwise it only names the row the vendor's call started.
    public static IReadOnlyList<RunSignal> SubagentStart(string agentId, string? agentType, DateTimeOffset at, IChatDisplayRules? rules) {
        if (rules?.StartsSubagentRows == true) return [new RunSignal.Identified(null, agentId)];

        // Keyed by the start too: an id can start a second run, and the record's own time keeps a replay one row.
        var key = $"agent:{agentId}:{at.UtcTicks}";
        return [new RunSignal.Started(key, agentType is { Length: > 0 } type ? type : "agent", "", at), new RunSignal.Identified(key, agentId)];
    }
}
