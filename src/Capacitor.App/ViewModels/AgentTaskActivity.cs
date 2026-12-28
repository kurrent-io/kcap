using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Claude;

namespace Capacitor.App.ViewModels;

/// The agent's own task list, folded from the transcript. Calls are kept in transcript order and the list
/// rebuilt from them, because a remote feed delivers older history after newer: an update by position means
/// nothing until the list it updates has arrived.
public sealed class AgentTaskActivity {
    sealed class Call(string id, string name, string? input) {
        public string Id => id;
        public string Name => name;
        public string? Input => input;
        public bool Succeeded { get; set; }
    }

    readonly List<Call> _calls = [];
    readonly Dictionary<string, Call> _waiting = new(StringComparer.Ordinal);

    public IReadOnlyList<ClaudeDesktopTask> Items { get; private set; } = [];

    /// True when the read changed the list.
    public bool Apply(IEnumerable<ChatProjectionResult> lines) => Read(lines, _calls.Count);

    /// As Apply, for lines that come before everything read so far.
    public bool Prepend(IEnumerable<ChatProjectionResult> lines) => Read(lines, 0);

    public void Clear() {
        _calls.Clear();
        _waiting.Clear();
        Items = [];
    }

    bool Read(IEnumerable<ChatProjectionResult> lines, int at) {
        var settled = false;
        foreach (var line in lines)
            foreach (var envelope in line.Envelopes) {
                if (envelope.ToolCallId is not { } callId) continue;
                if (envelope.Kind == AcpEventKind.ToolCall) {
                    if (envelope.ToolName is not { } name || !ClaudeDesktopTaskList.IsListTool(name)) continue;
                    var call = new Call(callId, name, envelope.ToolInputJson);
                    _calls.Insert(at++, call);
                    _waiting[callId] = call;
                } else if (envelope.Kind == AcpEventKind.ToolResult && _waiting.Remove(callId, out var call) && !envelope.ToolIsError) {
                    call.Succeeded = true;
                    settled = true;
                }
            }
        return settled && Fold();
    }

    bool Fold() {
        var items = _calls.Where(c => c.Succeeded)
            .Aggregate((IReadOnlyList<ClaudeDesktopTask>)[], (tasks, c) => ClaudeDesktopTaskList.Apply(tasks, c.Name, c.Input));
        if (items.SequenceEqual(Items)) return false;
        Items = items;
        return true;
    }
}
