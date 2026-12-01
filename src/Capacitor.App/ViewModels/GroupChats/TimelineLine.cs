namespace Capacitor.App.ViewModels.GroupChats;

/// Key is stable across rebuilds: "{sessionId}:{offset}" for a session line, "entry:{cursor}" or
/// "late:{sessionId}:{offset}" for a synthetic one.
public sealed record TimelineLine(string Key, ProjectedLine Line);
