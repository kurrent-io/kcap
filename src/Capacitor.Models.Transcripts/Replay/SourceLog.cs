using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Replay;

/// One source's events in stream order, each kept once.
sealed class SourceLog(RecordingSource source) {
    readonly Dictionary<Guid, int> _at = [];

    public RecordingSource Source => source;

    public SourceStart Start { get; set; } = SourceStart.Whole;

    public SourceEnd End { get; set; } = SourceEnd.Open;

    public List<CanonicalEvent> Events { get; } = [];

    public void Add(CanonicalEvent evt) {
        if (_at.TryAdd(evt.EventId, Events.Count)) Events.Add(evt);
    }

    public CanonicalEvent? Find(Guid id) => _at.TryGetValue(id, out var at) ? Events[at] : null;

    /// False when either is not here.
    public bool IsBefore(Guid first, Guid second) => _at.TryGetValue(first, out var one) && _at.TryGetValue(second, out var other) && one < other;

    /// The call a reference names; null when its event is not here or has no such slot.
    public ToolUseKey? Call(Guid eventId, uint slot) =>
        Find(eventId)?.Payload is AssistantToolCallsGenerated calls && slot < calls.ToolCalls.Count ? new(source, eventId, (int)slot) : null;

    public string CallId(ToolUseKey call) => ((AssistantToolCallsGenerated)Events[_at[call.EventId]].Payload).ToolCalls[call.Slot].CallId;
}
