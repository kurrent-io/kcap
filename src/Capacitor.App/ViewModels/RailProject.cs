using Capacitor.Cli.Core;

namespace Capacitor.App.ViewModels;

/// A project the rail can narrow to: its sessions are the rows whose repository is one of its repos.
/// One the viewer has not joined still opens, on whatever the server lets them see of it. A copy an older build
/// saved has no slug and no Joined, and only joined projects could be picked then.
/// Value-equal on the repo hashes as a sequence, so a persisted copy compares equal to a fresh read.
public sealed record RailProject(string Id, string Name, IReadOnlyList<string> RepoHashes, string? Slug = null, bool Joined = true) {
    public string Initial => Name.Length > 0 ? char.ToUpperInvariant(Name[0]).ToString() : "?";

    public bool Holds(AgentRow row) => RepoHashOf(row) is { } hash && RepoHashes.Contains(hash, StringComparer.Ordinal);

    /// A daemon row names its repository only by owner and name, which hash the way the server does;
    /// one with no remote has an owner only the server can hash, so it belongs to no project.
    internal static string? RepoHashOf(AgentRow row) =>
        row.RepoHash ?? (row.RepoGroupKey.StartsWith("repo:", StringComparison.Ordinal)
            && RepoHashHelper.TryParseRepoRef(row.RepoGroupKey["repo:".Length..], out var hash) ? hash : null);

    public bool Equals(RailProject? other) =>
        other is not null && Id == other.Id && Name == other.Name && Slug == other.Slug && Joined == other.Joined && RepoHashes.SequenceEqual(other.RepoHashes, StringComparer.Ordinal);

    public override int GetHashCode() => HashCode.Combine(Id, Name, RepoHashes.Count);
}
