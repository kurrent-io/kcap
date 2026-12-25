namespace Capacitor.Cli.Sqlite.History;

/// <summary>The streams one session's history is kept in. Only <see cref="Events"/> is ever anyone else's to read.</summary>
readonly record struct SessionStreams(string SessionId) {
    public string Events      => $"session:{SessionId}";
    public string Control     => $"control:{SessionId}";
    public string Attachments => $"attachments:{SessionId}";
    public string Dispatches  => $"dispatches:{SessionId}";

    /// <summary>What every source stream's name starts with.</summary>
    public string Sources => $"source:{SessionId}:";

    public string Source(string key) => Sources + key;
}
