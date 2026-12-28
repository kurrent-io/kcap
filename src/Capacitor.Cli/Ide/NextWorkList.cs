namespace Capacitor.Cli.Ide;

/// <summary>What <c>next_work/list</c> serves: the viewer's next work, in the server's order.</summary>
/// <param name="Refusal">Why there is none to read: <c>unavailable</c> (the server serves no next work),
/// <c>not_signed_in</c>, or <c>unknown</c> where the server did not answer.</param>
/// <param name="AsOf">When the server last settled the list.</param>
/// <param name="Partial">The server is still catching up, so items may be missing.</param>
/// <param name="Incomplete">Some sources could not be read, so items may be missing.</param>
internal sealed record NextWorkListResult(string? Refusal, DateTimeOffset? AsOf, bool Partial, bool Incomplete, NextWorkItem[] Items);

/// <summary>One item of next work. The label, because and evidence are tracker- or model-authored text, to show as
/// text and never as markup or a command.</summary>
/// <param name="TargetKey">The key <c>agents/prepare_next_work</c> and <c>agents/start</c> take, <c>wi:</c> or
/// <c>le:</c>.</param>
/// <param name="Href">The item's page, as an absolute URL.</param>
/// <param name="Repository">Its repository, <c>owner/name</c>, where the server named it.</param>
/// <param name="RepoHash">The server's hash for its repository.</param>
/// <param name="Arm">Which of the server's sources suggested it.</param>
/// <param name="Tier">The server's grouping, lowest first.</param>
/// <param name="TrackerStateAsOf">When the tracker's state it depends on was read.</param>
internal sealed record NextWorkItem(
    string TargetKey, string Kind, string? Id, string? Label, string? Href, string? Repository, string? RepoHash, string? Arm,
    int Tier, int? Rank, string? Because, NextWorkItemFacets? Facets, NextWorkItemEvidence[] Evidence, bool TrackerDependent,
    DateTimeOffset? TrackerStateAsOf);

/// <param name="OthersWaiting">How many other people are waiting on it.</param>
/// <param name="SightingCount">How many times it was seen.</param>
internal sealed record NextWorkItemFacets(int OthersWaiting, int? TrackerPriority, bool IsBug, int SightingCount, double StalenessDays);

internal sealed record NextWorkItemEvidence(
    string Kind, string? Source, string? Summary, string? Excerpt, string? LooseEndId, string? SessionId);
