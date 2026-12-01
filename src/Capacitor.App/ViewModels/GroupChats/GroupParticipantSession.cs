namespace Capacitor.App.ViewModels.GroupChats;

/// One session a participant wrote: its current one, or an earlier one it moved on from.
public sealed record GroupParticipantSession(string SessionId, string Label, string ActionText, string AccessibleName);
