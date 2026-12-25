using System.Text.Json;
using Capacitor.Models.Transcripts.Facts;

namespace Capacitor.Models.Transcripts.Harness.Claude;

public sealed class ClaudeFactContext(string sessionId) : FactContext {
    /// Claude Code writes earlier records again when it compacts. One from further back than this many responses or
    /// results is read as new.
    const int Remembered = 256;

    internal ClaudeTranscriptContext Recording { get; } = new(sessionId);

    /// The tool behind each call still without a result, however many there are: only the call names it.
    internal Dictionary<string, string> OpenCalls { get; } = new(StringComparer.Ordinal);

    internal ClaudeOpenResponse? Response { get; set; }

    internal Queue<string> ChargedResponses { get; } = new();

    /// The tool of each result's call by the result's event, empty when it had none, so that a copy is the same event.
    internal BoundedMap<string> SettledResults { get; } = new(Remembered);

    /// Each call read so far, by its event, so that a copy opens nothing.
    internal BoundedMap<bool> SeenCalls { get; } = new(Remembered);

    internal void Charged(string messageId) {
        if (ChargedResponses.Count >= Remembered) ChargedResponses.Dequeue();
        ChargedResponses.Enqueue(messageId);
    }

    /// The tool of the call a result answers. A copy of a result finds what the first one did, and leaves the calls as they are.
    internal string? ToolOf(Guid result, string callId) {
        var id = result.ToString();
        if (SettledResults.Contains(id)) return SettledResults[id] is { Length: > 0 } settled ? settled : null;

        OpenCalls.Remove(callId, out var tool);
        SettledResults.Set(id, tool ?? "");
        return tool;
    }

    public override string Save() => JsonSerializer.Serialize(new ClaudeFactState {
        Version          = ClaudeFactState.CurrentVersion,
        OpenPrompt       = Recording.UnansweredPrompt?.Id,
        OpenPromptParent = Recording.UnansweredPrompt?.ParentUuid,
        OpenLine         = Recording.OpenLine is { } line ? [.. line] : null,
        Answered         = Recording.Answered is { } answered ? [.. answered] : null,
        Retractions      = Recording.Retractions,
        OpenCalls        = OpenCalls.Count > 0 ? OpenCalls : null,
        Response         = Response,
        ChargedResponses = ChargedResponses.Count > 0 ? [.. ChargedResponses] : null,
        SettledResults   = SettledResults.Save(),
        SeenCalls        = SeenCalls.Save(),
    }, ClaudeFactJsonContext.Default.ClaudeFactState);

    internal static ClaudeFactContext? Load(string sessionId, string saved) {
        if (JsonSerializer.Deserialize(saved, ClaudeFactJsonContext.Default.ClaudeFactState) is not { Version: ClaudeFactState.CurrentVersion } state) return null;

        var context   = new ClaudeFactContext(sessionId) { Response = state.Response };
        var recording = context.Recording;
        if (state.OpenPrompt is { } prompt) recording.UnansweredPrompt = (prompt, state.OpenPromptParent);
        if (state.OpenLine is { } line) recording.OpenLine             = new(line, StringComparer.OrdinalIgnoreCase);
        if (state.Answered is { } answered) recording.Answered         = [.. answered];
        recording.Retractions = state.Retractions;
        foreach (var (id, tool) in state.OpenCalls ?? []) context.OpenCalls[id] = tool;
        foreach (var id in state.ChargedResponses ?? []) context.ChargedResponses.Enqueue(id);
        context.SettledResults.Load(state.SettledResults);
        context.SeenCalls.Load(state.SeenCalls);
        return context;
    }
}
