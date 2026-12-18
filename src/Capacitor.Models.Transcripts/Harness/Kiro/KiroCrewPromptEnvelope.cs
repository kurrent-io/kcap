namespace Capacitor.Models.Transcripts.Harness.Kiro;

/// Kiro Crew sends every prompt to `kiro-cli` wrapped in its own context (agent system prompt, runtime,
/// project, reply rules), from about 2 KB to tens of KB. The request follows a fixed marker.
public static class KiroCrewPromptEnvelope {
    const string RequestMarker = "[CURRENT USER REQUEST -- respond to this]\n";

    const string SystemPromptOpener = "[AGENT SYSTEM PROMPT]";

    /// The blocks a prompt can open with. Which one depends on Kiro's backend, the turn, and whether the chat was
    /// resumed, compacted or asked to answer again.
    static readonly string[] EnvelopeOpeners = [
        SystemPromptOpener, "[RUNTIME]", "[SESSION CONTEXT", HookOpener, "[SESSION RESUMED", "[REINJECTED AFTER COMPACTION", "[System: ",
    ];

    /// On KAS, what session-start hooks printed goes ahead of the envelope.
    const string HookOpener = "[Hook context]";
    const string HookCloser = "\n[End hook context]\n";

    /// Crew's line naming a headless run, ahead of its request: <c>[headless run cli:{id}]</c>.
    const string HeadlessRunNote = "[headless run ";

    /// Crew's own note ahead of a sub-agent's request, closed by a blank line.
    const string AwsNote = "[AWS ACCESS] ";
    const string SubagentRuntimeLine = "[RUNTIME] KiroCrew subagent";

    /// Every envelope names the Crew interface on its runtime line; the opener alone is too common a shape
    /// to discard a prompt's text on.
    const string CrewRuntimeLine = "[RUNTIME] KiroCrew ";

    /// Whether a title is only an envelope's opening line, which Kiro takes for a Crew session's title.
    public static bool IsEnvelopeTitle(string title) => Opens(title.AsSpan().TrimStart());

    /// Where Kiro cuts a prompt it records. A longer envelope loses its request.
    public const int RecordedLimit = 32_767;

    /// The prompt is an envelope Kiro cut off before the request: the person asked something that was not recorded.
    public static bool IsCutOff(string prompt) {
        if (prompt.Length < RecordedLimit || EnvelopeStart(prompt) is not { } start) return false;

        var envelope = prompt.AsSpan(start);

        return Opens(envelope)
            && !envelope.Contains(RequestMarker, StringComparison.Ordinal)
            && (envelope.StartsWith(SystemPromptOpener, StringComparison.Ordinal) || HasRuntimeLine(envelope));
    }

    /// The request inside an envelope, or the prompt unchanged when it is not one. The first marker is
    /// Crew's, so a marker the user typed stays part of their message.
    public static string Unwrap(string prompt) => RequestStart(prompt) is { } start ? prompt[start..] : prompt;

    /// <inheritdoc cref="RequestStart(ReadOnlySpan{char})"/>
    public static int? RequestStart(string prompt) => RequestStart(prompt.AsSpan());

    /// Where the request inside an envelope starts; it runs to the end. Null when the prompt is not one.
    public static int? RequestStart(ReadOnlySpan<char> prompt) {
        if (EnvelopeStart(prompt) is not { } envelopeStart || !Opens(prompt[envelopeStart..])) return null;

        var at = prompt[envelopeStart..].IndexOf(RequestMarker, StringComparison.Ordinal);
        if (at < 0) return null;

        var envelope = prompt.Slice(envelopeStart, at);
        if (!HasRuntimeLine(envelope)) return null;

        // Kept exactly as sent: a request can open with indented code.
        var start = envelopeStart + at + RequestMarker.Length;
        start += HeadlessRunLength(prompt[start..]);
        if (envelope.Contains(SubagentRuntimeLine, StringComparison.Ordinal)
         && prompt[start..].StartsWith(AwsNote, StringComparison.Ordinal)
         && prompt[start..].IndexOf("\n\n", StringComparison.Ordinal) is >= 0 and var noteEnd) start += noteEnd + 2;

        return prompt[start..].IsWhiteSpace() ? null : start;
    }

    /// The length of Crew's headless-run line and the blank lines after it; 0 when the request does not open with one.
    static int HeadlessRunLength(ReadOnlySpan<char> request) {
        if (!request.StartsWith(HeadlessRunNote, StringComparison.Ordinal)) return 0;

        var lineEnd = request.IndexOf('\n');

        return lineEnd < 0 || request[lineEnd - 1] != ']' ? 0 : request.Length - request[lineEnd..].TrimStart('\n').Length;
    }

    /// Past any hook output, which is arbitrary text: a marker quoted in it must not be taken for Crew's. Null
    /// when that output never ends.
    static int? EnvelopeStart(ReadOnlySpan<char> prompt) {
        if (!prompt.StartsWith(HookOpener, StringComparison.Ordinal)) return 0;

        var close = prompt.IndexOf(HookCloser, StringComparison.Ordinal);

        return close < 0 ? null : prompt.Length - prompt[(close + HookCloser.Length)..].TrimStart('\n').Length;
    }

    static bool Opens(ReadOnlySpan<char> text) {
        foreach (var opener in EnvelopeOpeners) if (text.StartsWith(opener, StringComparison.Ordinal)) return true;

        return false;
    }

    static bool HasRuntimeLine(ReadOnlySpan<char> envelope) =>
        envelope.StartsWith(CrewRuntimeLine, StringComparison.Ordinal)
     || envelope.Contains("\n" + CrewRuntimeLine, StringComparison.Ordinal);
}
