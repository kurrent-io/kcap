using System.Text.Json.Serialization;

namespace Capacitor.Cli.Daemon.Services.SharedWorkspaces;

/// <summary>One shared worktree: held while the workspace is adopted or any agent still runs in it. A
/// <see cref="FinalOutcome"/> marks a tombstone kept to answer a retried release; it holds nothing.</summary>
internal sealed record SharedWorkspaceHold(
    string WorkspaceId, string Path, string[] Agents, bool WorkspaceHeld, string? FinalOutcome, DateTimeOffset UpdatedAt) {
    [JsonIgnore]
    public bool IsHeld => FinalOutcome is null && (WorkspaceHeld || Agents.Length > 0);
}
