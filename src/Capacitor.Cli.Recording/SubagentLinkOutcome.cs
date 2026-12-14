namespace Capacitor.Cli.Recording;

/// <summary>The server's answer to a subagent link.</summary>
internal enum SubagentLinkOutcome {
    Linked,

    /// <summary>A session is not recorded yet, or the post did not get through: worth another try.</summary>
    NotYet,

    /// <summary>Refused for good, or the server has no such route.</summary>
    Refused,
}
