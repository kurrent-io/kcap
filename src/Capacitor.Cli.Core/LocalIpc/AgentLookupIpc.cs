namespace Capacitor.Cli.Core.LocalIpc;

/// <summary>A daemon's answers to which commands an agent has and which files a message can mention, before or after it
/// starts.</summary>
public static class AgentLookupIpc {
    public const string Capability = "agent-lookup/1";

    public const string NotReported = "not_reported";
    /// <summary>The coding tool could not be asked: it is missing, failed to start, crashed or timed out.</summary>
    public const string ProbeFailed = "probe_failed";
    public const string UnknownAgent = "unknown_agent";
    public const string FolderRefused = "folder_refused";
    public const string DaemonUnreachable = "daemon_unreachable";
    public const string DaemonOutdated = "daemon_outdated";
    public const string ServerOutdated = "server_outdated";
    public const string NotPermitted = "not_permitted";
}
