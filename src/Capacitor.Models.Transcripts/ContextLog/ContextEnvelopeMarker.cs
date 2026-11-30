namespace Capacitor.Models.Transcripts.ContextLog;

/// Opens every input a consumer dispatches through the context layer (the brief envelope, or the marker and the message
/// for the none and native tiers): a label for the agent, never a filter. A reader drops a user message only when the
/// input attribution credits that row to the consumer's own dispatch id; text that merely opens with the marker (typed
/// into a terminal, say) is kept. The daemon passes it through untouched.
public static class ContextEnvelopeMarker {
    public const string Line = "[kcap: context from the shared conversation follows]";

    public static bool Opens(string? text) => text?.TrimStart().StartsWith(Line, StringComparison.Ordinal) ?? false;
}
