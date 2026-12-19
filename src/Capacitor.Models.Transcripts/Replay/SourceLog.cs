using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Replay;

/// One source's events in stream order, each kept once.
sealed class SourceLog(RecordingSource source) {
    readonly Dictionary<Guid, CanonicalEvent> _byId = [];

    public RecordingSource Source => source;

    public SourceEnd End { get; set; } = SourceEnd.Open;

    public List<CanonicalEvent> Events { get; } = [];

    public void Add(CanonicalEvent evt) {
        if (_byId.TryAdd(evt.EventId, evt)) Events.Add(evt);
    }

    public CanonicalEvent? Find(Guid id) => _byId.GetValueOrDefault(id);

    /// The call a reference names; null when its event is not here or has no such slot.
    public ToolUseKey? Call(Guid eventId, uint slot) =>
        Find(eventId)?.Payload is AssistantToolCallsGenerated calls && slot < calls.ToolCalls.Count ? new(source, eventId, (int)slot) : null;

    public string CallId(ToolUseKey call) => ((AssistantToolCallsGenerated)_byId[call.EventId].Payload).ToolCalls[call.Slot].CallId;
}
