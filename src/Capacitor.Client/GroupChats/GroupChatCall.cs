namespace Capacitor.Client.GroupChats;

/// A closed outcome: a refusal carries the server's code, never shown to the user as is.
public sealed record GroupChatCall<T>(GroupChatCallKind Kind, T? Value = default, string? Code = null) where T : class;
