namespace Capacitor.Cli.Daemon.Harness.Antigravity;

/// <summary>What agy records in its own conversation database and leaves out of its stream-json output. Each read is
/// best-effort: null when the record is not there yet or cannot be read.</summary>
internal interface IAgyConversationStore {
    /// <summary>The model id of the conversation's newest generation.</summary>
    string? LatestModel(string conversationId);

    /// <summary>The text a tool step returned to the model, by its stream-json <c>step_index</c>.</summary>
    string? ToolResultText(string conversationId, long stepIndex);
}
