namespace Capacitor.App.ViewModels.GroupChats;

/// One stretch of the conversation under one main. The opening segment is the host's, with no start.
public sealed record GroupSegment(string ParticipantId, string? SessionId, string Vendor, DateTimeOffset? StartsAt);
