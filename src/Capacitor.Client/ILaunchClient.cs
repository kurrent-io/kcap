using System.Text.Json.Serialization;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Handoff;

namespace Capacitor.Client;

/// Model "", Effort null, PermissionMode null, CodexPosture null and AccountId null all mean
/// "vendor default" — the wire's own conventions (the server rejects a null model; the daemon
/// treats whitespace as no request). BaseRef null starts the worktree from the checkout's HEAD.
/// Visibility is the server's word (none or org); null leaves the agent to its owner.
/// StillWanted is asked, on any thread, once a connection is ready and before the launch is sent: waiting for
/// one can outlast the sign-in the launch was made under.
public sealed record LaunchRequest(
    string DaemonName, string RepoPath, string Vendor, string? Prompt,
    string Model = "", string? Effort = null, string? PermissionMode = null,
    IReadOnlyList<string>? AttachmentIds = null, CodexLaunchPosture? CodexPosture = null,
    HandoffLaunchStart? Handoff = null,
    ResumeLaunchPayload? Resume = null,
    string? BaseRef = null,
    string? AccountId = null,
    string? ProjectId = null,
    string? NextWorkTargetKey = null,
    Func<bool>? StillWanted = null,
    string? Visibility = null);

/// Unauthorized marks a server 401 — the caller routes it to sign-in instead of rendering the
/// raw transport message. Unconfirmed marks a call lost after it reached the hub: the server may
/// have accepted the launch, and only its agent appearing says so. Withdrawn marks one StillWanted stopped.
public sealed record LaunchOutcome(bool Started, string? AgentId, string? Error, bool Unauthorized = false, bool Withdrawn = false, bool Unconfirmed = false);

/// Starting a session goes through the SERVER, not the local socket: the local Spawn frame
/// resolves against the daemon's PTY launchers (claude and codex only), while the server's
/// RequestLaunchAgentV2 reaches every vendor through the runtime factories.
public interface ILaunchClient {
    Task<LaunchOutcome> StartAsync(LaunchRequest request, CancellationToken ct);

    /// The launch capabilities the server lists, such as <c>handoff/1</c>. Empty when the server
    /// answered without them, including a server that lacks the method; null when there was no answer
    /// (no live connection, or the call failed). Never throws.
    Task<IReadOnlySet<string>?> GetLaunchFeaturesAsync(CancellationToken ct);

    /// The launch feature a server lists once it forwards a base ref to the daemon. A server without it drops the field
    /// and starts from the checkout's HEAD.
    const string BaseRefFeature = "base-ref/1";
}

/// The RequestLaunchAgentV2 hub argument, serialized by SignalR through reflection. Member names
/// must match LaunchAgentRequestV2's properties — the hub binds by name.
// Explicit snake_case on every member: the names survive whatever naming policy the hub options
// carry, and a key that drifts from the server record binds null there without an error.
public sealed record LaunchAgentRequestV2Payload {
    [JsonPropertyName("daemon_name")]           public required string   DaemonName          { get; init; }
    [JsonPropertyName("prompt")]                public          string?  Prompt              { get; init; }
    [JsonPropertyName("model")]                 public required string   Model               { get; init; }
    [JsonPropertyName("effort")]                public          string?  Effort              { get; init; }
    [JsonPropertyName("repo_path")]             public required string   RepoPath            { get; init; }
    [JsonPropertyName("tools")]                 public          string[]? Tools              { get; init; }
    [JsonPropertyName("attachment_ids")]        public          string[]? AttachmentIds      { get; init; }
    [JsonPropertyName("visibility")]            public          string?  Visibility          { get; init; }
    [JsonPropertyName("grants")]                public          object[]? Grants             { get; init; }
    [JsonPropertyName("vendor")]                public required string   Vendor              { get; init; }
    [JsonPropertyName("codex_posture")]         public          CodexLaunchPosture? CodexPosture { get; init; }
    [JsonPropertyName("acp_permission_preset")] public          string?  AcpPermissionPreset { get; init; }
    // Omitted when null, so an unchosen mode leaves the payload an older server expects untouched.
    [JsonPropertyName("permission_mode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PermissionMode { get; init; }
    // Omitted when null: only a hand-off carries the block, and an older server never sees the key.
    [JsonPropertyName("handoff"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HandoffLaunchStart? Handoff { get; init; }
    // Omitted when null: only a resume carries the block, and an older server never sees the key.
    [JsonPropertyName("resume"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResumeLaunchPayload? Resume { get; init; }
    // Omitted when null, so a launch from HEAD leaves the payload an older server expects untouched.
    [JsonPropertyName("base_ref"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BaseRef { get; init; }
    // Omitted when null: a launch that names no account leaves the payload an older server
    // expects untouched.
    [JsonPropertyName("account_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AccountId { get; init; }
    // Omitted when null: a launch with no project picked leaves the payload an older server expects untouched.
    [JsonPropertyName("project_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProjectId { get; init; }
    // Omitted when null: only a picked next-work task carries it, and an older server never sees the key.
    [JsonPropertyName("next_work"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NextWorkLaunchTargetPayload? NextWork { get; init; }
}

/// The RequestLaunchAgentV2 argument, split from the transport so its shape is testable.
public static class LaunchPayload {
    public static LaunchAgentRequestV2Payload For(LaunchRequest r) => new() {
        DaemonName = r.DaemonName,
        Prompt     = string.IsNullOrWhiteSpace(r.Prompt) ? null : r.Prompt,
        Model      = r.Model.Trim(),   // "" = vendor default; the server rejects null
        Effort     = string.IsNullOrWhiteSpace(r.Effort) ? null : r.Effort,
        RepoPath   = r.RepoPath,
        Vendor     = r.Vendor,
        // Null, not an empty array: the server reads an empty array as "these ids, none of them".
        AttachmentIds = r.AttachmentIds is { Count: > 0 } ids ? [.. ids] : null,
        PermissionMode = string.IsNullOrWhiteSpace(r.PermissionMode) ? null : r.PermissionMode,
        CodexPosture   = r.CodexPosture,
        Handoff        = r.Handoff,
        Resume         = r.Resume,
        BaseRef        = string.IsNullOrWhiteSpace(r.BaseRef) ? null : r.BaseRef,
        AccountId      = string.IsNullOrWhiteSpace(r.AccountId) ? null : r.AccountId,
        ProjectId      = string.IsNullOrWhiteSpace(r.ProjectId) ? null : r.ProjectId,
        NextWork       = string.IsNullOrWhiteSpace(r.NextWorkTargetKey) ? null : new NextWorkLaunchTargetPayload(r.NextWorkTargetKey),
        Visibility     = string.IsNullOrWhiteSpace(r.Visibility) ? null : r.Visibility,
    };
}
