using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

/// One row of the server's session listing.
public sealed record RepoSessionDto {
    [JsonPropertyName("session_id")]        public required string SessionId { get; init; }
    [JsonPropertyName("slug")]              public string? Slug { get; init; }
    [JsonPropertyName("title")]             public string? Title { get; init; }
    [JsonPropertyName("owner")]             public RepoSessionOwnerDto? Owner { get; init; }
    [JsonPropertyName("vendor")]            public string? Vendor { get; init; }
    /// "active" or "ended".
    [JsonPropertyName("status")]            public required string Status { get; init; }
    [JsonPropertyName("stale")]             public bool Stale { get; init; }
    [JsonPropertyName("started_at")]        public required DateTimeOffset StartedAt { get; init; }
    [JsonPropertyName("ended_at")]          public DateTimeOffset? EndedAt { get; init; }
    [JsonPropertyName("last_activity_at")]  public required DateTimeOffset LastActivityAt { get; init; }
    [JsonPropertyName("primary_repo_hash")] public string? PrimaryRepoHash { get; init; }
    [JsonPropertyName("is_primary")]        public bool IsPrimary { get; init; }
    [JsonPropertyName("branch")]            public string? Branch { get; init; }
    [JsonPropertyName("cwd")]               public string? Cwd { get; init; }
    [JsonPropertyName("last_prompt")]       public string? LastPrompt { get; init; }
    /// Null when the server does not send the field at all; Items is null where an older server withheld them.
    [JsonPropertyName("pull_requests")]     public RepoSessionPullRequests? PullRequests { get; init; }
    /// Where the session was recorded. Listed to the owner only; null from an older server, and for a
    /// session recorded before its CLI reported it.
    [JsonPropertyName("recording")]         public RepoSessionRecordingDto? Recording { get; init; }
    /// A live flow participant parked between rounds: no agent runs it until the flow resumes it. An older
    /// server does not send it.
    [JsonPropertyName("parked")]            public bool Parked { get; init; }
    [JsonPropertyName("repo")]              public RepoSessionRepositoryDto? Repo { get; init; }
    /// The session's kcap id, the same on every lane. Absent from an older server.
    [JsonPropertyName("kcap_session_id")]   public string? KcapSessionId { get; init; }
    /// The kcap id of the session this one continues; absent when there is none, or the viewer may not see it.
    [JsonPropertyName("continues_kcap_session_id")] public string? ContinuesKcapSessionId { get; init; }
    /// Null when the session sits in no work item the viewer can see, and from a server without work items version 2.
    [JsonPropertyName("work_item")]         public RepoSessionWorkItemDto? WorkItem { get; init; }
    /// True once an active session's turn ended, false while one runs. Null when unknown, and from an older server.
    [JsonPropertyName("awaiting_input")]    public bool? AwaitingInput { get; init; }
}
