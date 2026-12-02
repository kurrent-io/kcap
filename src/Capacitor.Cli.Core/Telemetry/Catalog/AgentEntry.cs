namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>Where the user opened a session from in the desktop app.</summary>
public enum AgentEntry { Rail, Notification, Search, PullRequest, Restore, Other }

public static class AgentEntries {
    public static string Wire(this AgentEntry entry) => entry switch {
        AgentEntry.Rail         => "rail",
        AgentEntry.Notification => "notification",
        AgentEntry.Search       => "search",
        AgentEntry.PullRequest  => "pull_request",
        AgentEntry.Restore      => "restore",
        _                       => "other",
    };
}
