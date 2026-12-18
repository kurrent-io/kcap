using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

/// One agent instance as the server's UI-facing wire presents it (HTTP GET api/agent-instances
/// and hub payloads alike). Property NAMES are the contract on both transports — pinned
/// explicitly so no serializer policy can move them — and the server ignores members it does not
/// know, so additions here are always trailing and nullable.
public sealed record AgentInstanceDto {
    [JsonPropertyName("agent_id")]          public required string AgentId { get; init; }
    [JsonPropertyName("session_id")]        public string? SessionId { get; init; }
    [JsonPropertyName("status")]            public required string Status { get; init; }
    [JsonPropertyName("prompt")]            public string? Prompt { get; init; }
    [JsonPropertyName("model")]             public string? Model { get; init; }
    [JsonPropertyName("effort")]            public string? Effort { get; init; }
    [JsonPropertyName("repo_path")]         public string? RepoPath { get; init; }
    [JsonPropertyName("client_connected")]  public bool ClientConnected { get; init; }
    [JsonPropertyName("registered_at")]     public DateTime RegisteredAt { get; init; }
    [JsonPropertyName("repo_owner")]        public string? RepoOwner { get; init; }
    [JsonPropertyName("repo_name")]         public string? RepoName { get; init; }
    [JsonPropertyName("repo_hash")]         public string? RepoHash { get; init; }
    [JsonPropertyName("pr_number")]         public int? PrNumber { get; init; }
    [JsonPropertyName("pr_url")]            public string? PrUrl { get; init; }
    [JsonPropertyName("pr_title")]          public string? PrTitle { get; init; }
    [JsonPropertyName("failure_reason")]    public string? FailureReason { get; init; }
    [JsonPropertyName("owner_user_id")]     public string? OwnerUserId { get; init; }
    [JsonPropertyName("visibility_mode")]   public string? VisibilityMode { get; init; }
    [JsonPropertyName("grants")]            public AccessGrant[]? Grants { get; init; }
    [JsonPropertyName("vendor")]            public string? Vendor { get; init; }
    [JsonPropertyName("ended_at")]          public DateTime? EndedAt { get; init; }
    [JsonPropertyName("status_changed_at")] public DateTime? StatusChangedAt { get; init; }
    [JsonPropertyName("sandbox_policy")]    public string? SandboxPolicy { get; init; }
    [JsonPropertyName("approval_policy")]   public string? ApprovalPolicy { get; init; }
    [JsonPropertyName("daemon_name")]       public string? DaemonName { get; init; }
    [JsonPropertyName("permission_preset")] public string? PermissionPreset { get; init; }
    [JsonPropertyName("account_directory")] public string? AccountDirectory { get; init; }
    [JsonPropertyName("account_id")]        public string? AccountId { get; init; }
    [JsonPropertyName("account_label")]     public string? AccountLabel { get; init; }
    [JsonPropertyName("terminal_dialog")]   public AgentTerminalDialog? TerminalDialog { get; init; }
    [JsonPropertyName("title")]             public string? Title { get; init; }
    /// Unlike RegisteredAt, a daemon re-registering the agent does not move it. Absent from an older server.
    [JsonPropertyName("session_started_at")] public DateTimeOffset? SessionStartedAt { get; init; }
    /// Whether SendTerminalInput reaches the agent's terminal; false from a server that predates it.
    [JsonPropertyName("terminal_input")]    public bool TerminalInput { get; init; }
    /// Absent while the server has agent privileges off, and from a server that predates them.
    [JsonPropertyName("viewer_rights")]     public AgentViewerRightsDto? ViewerRights { get; init; }
    /// A Claude Code session in its owner's own terminal that a daemon steers rather than hosts. False from an older server.
    [JsonPropertyName("attached")]          public bool Attached { get; init; }
    /// An attached agent whose mod stops its running turn when its owner interrupts it. False from an older server.
    [JsonPropertyName("mod_interrupts")]    public bool ModInterrupts { get; init; }
    /// The daemon's launch kind: Default, Review or ReviewFlow. Absent from an older server, which the composer treats as Default.
    [JsonPropertyName("launch_kind")]       public string? LaunchKind { get; init; }
    /// The kcap id of the session the agent runs. Absent from an older server, and while it is not known.
    [JsonPropertyName("kcap_session_id")]   public string? KcapSessionId { get; init; }
    /// The agent ended its turn and nothing has reached it since; false while a turn runs. Status turns idle only after a
    /// quiet spell. Null for an agent the viewer does not hold in full, while the server cannot tell, and from an older server.
    [JsonPropertyName("awaiting_input")]    public bool? AwaitingInput { get; init; }
    /// The commands the agent's harness offers. Absent until its daemon reports them, and from an older server.
    [JsonPropertyName("commands")]          public AgentSlashCommands? Commands { get; init; }
}

public sealed record AccessGrant {
    [JsonPropertyName("grant_type")]   public required string GrantType { get; init; }
    [JsonPropertyName("grantee_id")]   public required string GranteeId { get; init; }
    [JsonPropertyName("grantee_name")] public required string GranteeName { get; init; }
}
