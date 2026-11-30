namespace Capacitor.Remote.Models;

/// Literals the server sends for a group, its participants and its turns; a test pins each to the server.
public static class GroupChatStates {
    public const string Open = "open";
    public const string Closed = "closed";
    public const string Invited = "invited";
    public const string Launching = "launching";
    public const string Live = "live";
    public const string Stopped = "stopped";
    public const string Left = "left";
    public const string Waiting = "waiting";
    public const string Running = "running";
    public const string Held = "held";
    public const string Unclear = "unclear";
    public const string Failed = "failed";
    public const string Settled = "settled";
    public const string Cancelled = "cancelled";
    public const string Refused = "refused";
}
