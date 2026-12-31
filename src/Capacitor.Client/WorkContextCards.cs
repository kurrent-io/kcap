using Capacitor.Cli.Core.WorkItems;

namespace Capacitor.Client;

/// How one read merges into the card already shown, section by section: a failed section keeps its
/// last values for the same primary and marks the card stale, an authoritative empty answer clears
/// it, and a terminal answer clears everything the server gave.
public static class WorkContextCards {
    /// The name a contributor the viewer owns is given.
    public const string ViewerName = "You";
    /// The name a contributor is given when nothing names them but an opaque id.
    public const string UnknownName = "Someone";

    public static WorkContextCard Apply(WorkContextCard previous, WorkContextRead read, WorkContextRequester? requester) =>
        read.Kind switch {
            WorkContextReadKind.Ready          => ApplyReady(previous, read, requester),
            WorkContextReadKind.SignedOut      => WorkContextCard.Empty(WorkContextPhase.SignedOut),
            WorkContextReadKind.NotInPlan      => WorkContextCard.Empty(WorkContextPhase.NotInPlan),
            WorkContextReadKind.SessionUnknown => WorkContextCard.Empty(WorkContextPhase.SessionUnknown),
            WorkContextReadKind.Unreachable when previous.Phase is WorkContextPhase.Ready or WorkContextPhase.NoWorkItem =>
                previous with { IsStale = true },
            _ => previous with { Phase = WorkContextPhase.Unreachable },
        };

    /// Names the contributors again for no viewer.
    public static WorkContextCard ForgetViewer(WorkContextCard card, WorkContextRequester? requester) =>
        WithViewer(card, null, requester);

    static WorkContextCard WithViewer(WorkContextCard card, ViewerIdentityDto? viewer, WorkContextRequester? requester) =>
        card with { Viewer = viewer, Contributors = People(card.ContributorRows, viewer, requester, card.Contributors) };

    static WorkContextCard ApplyReady(WorkContextCard previous, WorkContextRead read, WorkContextRequester? requester) {
        if (read.Primary is null)
            return WorkContextCard.Empty(WorkContextPhase.NoWorkItem) with { IsStale = read.SummaryFailed, Viewer = read.Viewer };

        var card = WithViewer(previous, read.Viewer, requester);
        var requested = read.Primary.WorkItemId;
        var served = read.Item?.WorkItemId;
        var samePrimary = served is not null
            ? Same(served, card.PrimaryId)
            : Same(requested, card.RequestedId) || Same(requested, card.PrimaryId);
        card = card with { RequestedId = requested, PrimaryId = served ?? (samePrimary ? card.PrimaryId : requested) };

        // A failed parts read keeps the last title for the same work item, as a failed item read does.
        var titleFromParts = read.Parts is not null || (read.PartsFailed && samePrimary && card.TitleFromParts);
        if (read.Item is { } item) card = ApplyItem(card, item, read.Assignments, requester, withTitle: !titleFromParts);
        else if (!samePrimary) card = ClearItem(card) with { Title = read.Primary.Label };
        if (read.Parts is { } parts) card = card with { Title = parts.WorkItem.Title };

        if (read is { TopologyFailed: false, Topology: { } topology }) card = ApplyTopology(card, topology);
        else if (!samePrimary) card = ClearTopology(card);

        return card with {
            Phase = WorkContextPhase.Ready, TitleFromParts = titleFromParts,
            IsStale = read.ItemFailed || read.TopologyFailed || read.SummaryFailed || read.PartsFailed,
        };
    }

    static WorkContextCard ApplyItem(WorkContextCard card, WorkItemDto item, IReadOnlyList<SessionWorkItemAssignmentDto> assignments,
            WorkContextRequester? requester, bool withTitle) {
        var key = FirstNonBlank(item.Key?.ShortKey);
        // An item with no tracker or generated title arrives with its key as the title.
        var title = FirstNonBlank(item.EnrichedTitle, item.Title) ?? "";
        var attached = new HashSet<string>(assignments.Select(a => a.WorkItemId), StringComparer.Ordinal);
        WorkItemContributorDto[] rows = [.. item.Contributors];
        return card with {
            SeedIssueIdentity = item.Key is { } seed ? SeedIdentity(seed) : null,
            SeedKey = item.Key,
            Key = key,
            Title = !withTitle ? card.Title : string.Equals(title, key, StringComparison.OrdinalIgnoreCase) ? "" : title,
            Overview = item.IsOverviewMechanical ? null : FirstNonBlank(item.Overview),
            StateKind = item.State?.Kind,
            Parts = [.. item.Parts.OrderBy(p => p.Ordinal).Select(p => new WorkContextPart(p.WorkItemId, p.Title, PartMark(p, attached)))],
            Issues = Issues(item.Links.Where(l => l is { Kind: "issue", LinkClass: "link" })),
            ContributorRows = rows,
            Contributors = People(rows, card.Viewer, requester, card.Contributors),
            SessionCount = item.SessionCount,
        };
    }

    static WorkContextCard ClearItem(WorkContextCard card) => card with {
        SeedIssueIdentity = null, SeedKey = null, Key = null, Title = "", Overview = null, StateKind = null,
        Parts = [], Issues = [], ContributorRows = [], Contributors = [], SessionCount = 0,
    };

    static WorkContextCard ApplyTopology(WorkContextCard card, WorkItemTopologyDto topology) => card with {
        PartOf = topology.PartOf is { } partOf ? Ref(partOf) : null,
        BlockedBy = [.. topology.BlockedBy.Select(Ref)],
        Blocks = [.. topology.Blocks.Select(Ref)],
        Cycle = topology.Cycle,
    };

    static WorkContextCard ClearTopology(WorkContextCard card) => card with { PartOf = null, BlockedBy = [], Blocks = [], Cycle = "none" };

    static WorkContextRef Ref(WorkItemRefDto item) => new(item.WorkItemId, item.Title);

    /// GitHub numbers issues and pull requests in one sequence, so a seed spelled `!N` can be the
    /// issue `#N` of its repository; other providers number them apart.
    static string SeedIdentity(WorkItemKeyDto seed) =>
        IssueIdentity("issue", seed.Provider, seed.Provider == "github" ? seed.Value.Replace('!', '#') : seed.Value);

    static WorkContextPartMark PartMark(WorkItemPartDto part, HashSet<string> attached) =>
        part.IsSettled ? WorkContextPartMark.Settled
        : attached.Contains(part.WorkItemId) ? WorkContextPartMark.ThisSession
        : WorkContextPartMark.Unknown;

    /// ShortKey is display text only: two null-URL issues from different repos can share `#42`.
    /// Two links are one issue when their URLs match or when the server's kind/provider/value
    /// tuple does: the tuple names the issue, so URLs that differ only in spelling still collapse.
    static WorkContextIssue[] Issues(IEnumerable<WorkItemLinkDto> links) {
        var issues = new List<WorkContextIssue>();
        foreach (var link in links) {
            var identity = IssueIdentity(link.Kind, link.Provider, link.Value);
            var same = issues.FindIndex(issue =>
                link.Url is { Length: > 0 } url && issue.Url is { Length: > 0 } existing
                    && string.Equals(existing, url, StringComparison.OrdinalIgnoreCase)
                || string.Equals(issue.Identity, identity, StringComparison.Ordinal));
            if (same >= 0) {
                // The collapsed link may be the one the server marked.
                if (link.IsSeed) issues[same] = issues[same] with { IsSeed = true };
                continue;
            }
            issues.Add(new WorkContextIssue(
                link.ShortKey, FirstNonBlank(link.Title) ?? "", link.Url, link.State, link.Kind, link.Provider, link.Value, link.IsSeed));
        }
        return [.. issues];
    }

    internal static string IssueIdentity(string kind, string provider, string value) => string.Join('\u001f', kind, provider, value);

    static WorkContextPerson[] People(IReadOnlyList<WorkItemContributorDto> rows, ViewerIdentityDto? viewer,
            WorkContextRequester? requester, IReadOnlyList<WorkContextPerson> shown) =>
        [.. rows.Select(row => {
            var owned = viewer?.Owns(row.UserId) == true;
            return new WorkContextPerson(row.UserId, PersonName(row, owned, requester, shown),
                owned ? viewer!.AvatarUrl ?? row.AvatarUrl : row.AvatarUrl, row.LastActivityAt, owned);
        })];

    /// DisplayName is null for an owner with no user row; the session requester's email/name
    /// stands in when it is the same person, else the name last shown for the id.
    static string PersonName(WorkItemContributorDto row, bool owned, WorkContextRequester? requester, IReadOnlyList<WorkContextPerson> shown) {
        if (owned) return ViewerName;
        if (HumanLabel(row.DisplayName) is { } display) return display;
        if (string.Equals(row.UserId, requester?.Id, StringComparison.Ordinal)
            && HumanLabel(FirstNonBlank(requester?.Display, requester?.Id)) is { } mine)
            return mine;
        if (shown.FirstOrDefault(p => string.Equals(p.UserId, row.UserId, StringComparison.Ordinal)) is { } previous
            && previous.Name != ViewerName && HumanLabel(previous.Name) is { } kept)
            return kept;
        return HumanLabel(row.UserId) ?? UnknownName;
    }

    static string? HumanLabel(string? value) {
        var label = FirstNonBlank(value);
        if (label is null || IsOpaqueUserId(label)) return null;
        return label;
    }

    /// A WorkOS id (`user_` + ULID) is not a name. `github:` ids stay visible: they are the
    /// fallback for a contributor with no display name.
    static bool IsOpaqueUserId(string value) {
        if (!value.StartsWith("user_", StringComparison.Ordinal) || value.Length < 25) return false;
        for (var i = 5; i < value.Length; i++)
            if (!char.IsAsciiLetterOrDigit(value[i])) return false;
        return true;
    }

    static string? FirstNonBlank(params string?[] values) {
        foreach (var value in values)
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        return null;
    }

    static bool Same(string a, string? b) => string.Equals(a, b, StringComparison.Ordinal);
}
