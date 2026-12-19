using System.Text.Json;
using Capacitor.Models.Transcripts.Facts;

namespace Capacitor.Models.Transcripts.Harness.Claude;

public sealed class ClaudeFactContext(string sessionId) : FactContext {
    /// Claude writes the blocks of one response next to each other, so a few ids are enough to know a straggler.
    const int MaxChargedResponses = 32;

    internal ClaudeTranscriptContext Recording { get; } = new(sessionId);

    /// The tool behind each call still without a result: only the call names it.
    internal BoundedMap<string> OpenCalls { get; } = new(512);

    internal ClaudeOpenResponse? Response { get; set; }

    internal Queue<string> ChargedResponses { get; } = new();

    internal void Charged(string messageId) {
        if (ChargedResponses.Count >= MaxChargedResponses) ChargedResponses.Dequeue();
        ChargedResponses.Enqueue(messageId);
    }

    public override string Save() => JsonSerializer.Serialize(new ClaudeFactState {
        Version          = ClaudeFactState.CurrentVersion,
        OpenPrompt       = Recording.UnansweredPrompt?.Id,
        OpenPromptParent = Recording.UnansweredPrompt?.ParentUuid,
        OpenLine         = Recording.OpenLine is { } line ? [.. line] : null,
        Answered         = Recording.Answered is { } answered ? [.. answered] : null,
        Retractions      = Recording.Retractions,
        OpenCalls        = OpenCalls.Save(),
        Response         = Response,
        ChargedResponses = ChargedResponses.Count > 0 ? [.. ChargedResponses] : null,
    }, ClaudeFactJsonContext.Default.ClaudeFactState);

    internal static ClaudeFactContext? Load(string sessionId, string saved) {
        if (JsonSerializer.Deserialize(saved, ClaudeFactJsonContext.Default.ClaudeFactState) is not { Version: ClaudeFactState.CurrentVersion } state) return null;

        var context   = new ClaudeFactContext(sessionId) { Response = state.Response };
        var recording = context.Recording;
        if (state.OpenPrompt is { } prompt) recording.UnansweredPrompt = (prompt, state.OpenPromptParent);
        if (state.OpenLine is { } line) recording.OpenLine             = new(line, StringComparer.OrdinalIgnoreCase);
        if (state.Answered is { } answered) recording.Answered         = [.. answered];
        recording.Retractions = state.Retractions;
        context.OpenCalls.Load(state.OpenCalls);
        foreach (var id in state.ChargedResponses ?? []) context.ChargedResponses.Enqueue(id);
        return context;
    }
}
