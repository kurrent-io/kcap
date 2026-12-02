using Capacitor.Cli.Core;

namespace Capacitor.App.ViewModels;

/// Whether a transcript read settled a call to kcap's wake-up tools, so the session's wake-ups are read again the
/// moment the call lands. Claude Code's own ScheduleWakeup is not one: the catalogue only matches kcap's servers.
public sealed class WakeUpActivity {
    readonly HashSet<string> _calls = new(StringComparer.Ordinal);

    /// True once per read that settled any, however many it settled.
    public bool Apply(IEnumerable<ChatProjectionResult> lines) {
        var settled = false;
        foreach (var line in lines)
            foreach (var envelope in line.Envelopes) {
                if (envelope.ToolCallId is not { } callId) continue;
                if (envelope.Kind == AcpEventKind.ToolCall) {
                    if (KcapToolCatalogue.Match(envelope.ToolName)?.Tool is "schedule_wakeup" or "cancel_wakeup") _calls.Add(callId);
                } else if (envelope.Kind == AcpEventKind.ToolResult && _calls.Remove(callId) && !envelope.ToolIsError) {
                    settled = true;
                }
            }
        return settled;
    }

    public void Clear() => _calls.Clear();
}
