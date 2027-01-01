using System.Collections.ObjectModel;
using System.Reactive;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

public sealed partial class WorkItemPageViewModel {
    readonly Dictionary<string, string> _containerIdBySessionId = new(StringComparer.Ordinal);
    Dictionary<string, AgentRow> _agentRowsBySessionId = new(StringComparer.Ordinal);
    List<string> _partOrder = [];
    bool _isRebuildHeld;
    bool _isRebuildPending;

    internal WorkItemPageBlockerGraph BlockerGraph { get; private set; } = WorkItemPageBlockerGraph.Empty;

    internal IReadOnlyList<WorkItemPartDetailDto> PartDetails => _read?.Parts ?? [];

    public void HoldRebuilds(bool held) {
        _isRebuildHeld = held;
        if (held || !_isRebuildPending) return;
        _isRebuildPending = false;
        Rebuild();
    }

    internal IEnumerable<(string Id, string Title)> ListBlockers(string partId) =>
        PartDetails
            .Where(other => BlockerGraph.IsBlockedBy(partId, other.WorkItemId))
            .Select(other => (other.WorkItemId, other.Title));

    internal bool IsWaitingOnViewer(WorkItemPageSession session) =>
        _agentRowsBySessionId.TryGetValue(session.SessionId, out var row) && _agentsNeedingYou.Contains(row.Id);

    void Rebuild() {
        if (_isRebuildHeld) {
            _isRebuildPending = true;
            return;
        }
        if (_read is not { } read) return;

        UpdateHeader(read);
        ShowResources(read);

        _agentRowsBySessionId = IndexAgentRowsBySessionId();
        _containerIdBySessionId.Clear();
        _pending.ResolveSessionMoves(read.Sessions, WorkItemId);
        BlockerGraph = _pending.ResolveBlockers(read.Parts);

        var parts = CreateParts(read);
        _partOrder = [.. parts.Select(part => part.Id)];

        Tree = WorkItemPageTree.Create(parts);
        UpdateProgress(parts);
        UpdateGroups(parts, read);
    }

    void UpdateHeader(WorkItemPartsDto read) {
        Title = read.WorkItem.Title;
        Status = WorkStatusExtensions.ParseWorkStatus(read.Status);
        Goal = string.IsNullOrWhiteSpace(read.Goal) ? null : read.Goal.Trim();
    }

    void UpdateProgress(IReadOnlyList<WorkItemPagePart> parts) {
        var doneCount = parts.Count(part => part.Status == WorkStatus.Done);
        ProgressText = parts.Count == 0 ? "" : $"{doneCount}/{parts.Count}";
        SlicesDoneText = $"{doneCount} of {parts.Count} {(parts.Count == 1 ? "slice" : "slices")} done";
        HasSlices = parts.Count > 0;
        ShowsNoSlices = parts.Count == 0 && Composing is null;
        ProgressSweep = parts.Count == 0 ? 0 : 360.0 * doneCount / parts.Count;
    }

    void UpdateGroups(IReadOnlyList<WorkItemPagePart> parts, WorkItemPartsDto read) {
        var statusGroups = Enum.GetValues<WorkStatus>().ToDictionary(
            status => status,
            status => new WorkItemPageStatusGroup(status: status, parts: new([.. parts.Where(part => part.Status == status)]), page: this));
        var looseEndsGroup = new WorkItemPageLooseEndsGroup(
            looseEnds: CreateLooseEnds(read),
            page: this);
        var otherSessionsGroup = new WorkItemPageOtherSessionsGroup(sessions: CreateSessions(read, WorkItemId), page: this);

        WorkItemPageGroup[] listOrder = [
            .. Enum.GetValues<WorkStatus>().Where(status => status != WorkStatus.Done).Select(status => statusGroups[status]),
            looseEndsGroup,
            statusGroups[WorkStatus.Done],
            otherSessionsGroup,
        ];
        Groups = new([.. listOrder.Where(group => group.Count > 0 || group is WorkItemPageStatusGroup { IsComposing: true })]);
        StatusGroups = new([.. Groups.Where(group => group is WorkItemPageStatusGroup)]);
        LooseEnds = looseEndsGroup.Count > 0 ? looseEndsGroup : null;
        OtherSessions = otherSessionsGroup.Count > 0 ? otherSessionsGroup : null;
    }

    // A loose end that reads the same keeps its row, so an opened one stays open.
    ReadOnlyCollection<WorkItemPageLooseEnd> CreateLooseEnds(WorkItemPartsDto read) {
        var shown = (LooseEnds as WorkItemPageLooseEndsGroup)?.LooseEnds ?? ReadOnlyCollection<WorkItemPageLooseEnd>.Empty;
        return new([.. read.LooseEnds.Select(looseEnd =>
            shown.FirstOrDefault(row => row.LooseEndId == looseEnd.LooseEndId && row.Text == looseEnd.Text)
            ?? new WorkItemPageLooseEnd(looseEnd.LooseEndId, looseEnd.Text))]);
    }

    List<WorkItemPagePart> CreateParts(WorkItemPartsDto read) =>
        [.. _pending.Order(read.Parts).Select(part => new WorkItemPagePart(
            read: part,
            status: WorkStatusExtensions.ParseWorkStatus(_pending.ResolveStatus(part.WorkItemId, part.Status)),
            sessions: CreateSessions(read, part.WorkItemId),
            page: this))];

    ReadOnlyCollection<WorkItemPageSession> CreateSessions(WorkItemPartsDto read, string containerId) {
        List<WorkItemPageSession> sessions = [];
        foreach (var sessionId in _pending.ListSessionsIn(containerId, read.Sessions, WorkItemId)) {
            _containerIdBySessionId[sessionId] = containerId;
            sessions.Add(CreateSession(sessionId, read.Sessions));
        }
        return sessions.AsReadOnly();
    }

    WorkItemPageSession CreateSession(string sessionId, IReadOnlyList<WorkItemSessionDto> readSessions) {
        if (_agentRowsBySessionId.TryGetValue(sessionId, out var row)) return CreateSessionFromAgentRow(sessionId, row);
        if (readSessions.FirstOrDefault(session => session.SessionId == sessionId) is { } readSession) return CreateSessionFromRead(readSession);
        return new(sessionId, $"Session {sessionId[..Math.Min(8, sessionId.Length)]}", Subtitle: null, Vendor: null);
    }

    WorkItemPageSession CreateSessionFromAgentRow(string sessionId, AgentRow row) {
        var lastActive = row.LastActivityAt ?? row.CreatedAt;
        var lastActiveUtc = lastActive.Kind == DateTimeKind.Local ? lastActive.ToUniversalTime() : DateTime.SpecifyKind(lastActive, DateTimeKind.Utc);
        var age = FormatRelativeTime(new DateTimeOffset(lastActiveUtc));
        var subtitle = row.RepoGroupLabel is { Length: > 0 } repo ? $"{repo} · {age}" : age;
        return new(sessionId, GetDisplayTitle(row.Title), subtitle, row.Vendor);
    }

    WorkItemPageSession CreateSessionFromRead(WorkItemSessionDto session) => new(
        session.SessionId,
        GetDisplayTitle(session.Title),
        session.LastActivityAt is { } lastActive ? FormatRelativeTime(lastActive) : null,
        session.Vendor);

    WorkItemPageSession CreateExternalSession(string sessionId) => new(
        sessionId,
        GetDisplayTitle(_directory.Rows.Items.FirstOrDefault(row => row.SessionId == sessionId)?.Title),
        Subtitle: null,
        Vendor: null);

    Dictionary<string, AgentRow> IndexAgentRowsBySessionId() {
        var rows = new Dictionary<string, AgentRow>(StringComparer.Ordinal);
        foreach (var row in _directory.Rows.Items)
            if (row.SessionId is { Length: > 0 } sessionId) rows.TryAdd(sessionId, row);
        return rows;
    }

    static string GetDisplayTitle(string? title) => title is { Length: > 0 } ? title : "Untitled session";

    string FormatRelativeTime(DateTimeOffset time) => RelativeTime.Ago(time, _time.GetUtcNow(), _time.LocalTimeZone);

    CancellationTokenSource? _pageLifetime;

    public ReadOnlyCollection<WorkItemPageLink> Links { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = ReadOnlyCollection<WorkItemPageLink>.Empty;

    public ReadOnlyCollection<WorkItemPublishedPage> Pages { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = ReadOnlyCollection<WorkItemPublishedPage>.Empty;

    public PageViewerViewModel? PageViewer { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public ReactiveCommand<WorkItemPageLink, Unit> OpenLinkCommand { get; }
    public ReactiveCommand<WorkItemPublishedPage, Unit> OpenPageCommand { get; }
    public ReactiveCommand<Unit, Unit> ClosePageCommand { get; }

    void ShowResources(WorkItemPartsDto read) {
        Links = new([.. WorkItemPageLink.From(read.Links).Concat(read.Parts.SelectMany(part => WorkItemPageLink.From(part.Links, part.Title))).DistinctBy(link => link.Url ?? link.ShortKey).OrderBy(link => link.IsSettled)]);
        ShowsNoLinks = Links.Count == 0;
        Pages = new([.. read.Pages.Select(page => new WorkItemPublishedPage(page.ArtefactId,
            string.IsNullOrWhiteSpace(page.Title) ? "Untitled page" : page.Title,
            $"Page · v{page.LatestVersion} · {FormatRelativeTime(page.UpdatedAt)}",
            page.Url))]);
        ShownLinks.Set(Links);
        ShownPages.Set(Pages);
    }

    void OpenLink(WorkItemPageLink link) {
        if (link.Url is { } url) _openUrl?.Invoke(url);
    }

    void OpenPage(WorkItemPublishedPage page) {
        if (PageViewer?.ArtefactId == page.ArtefactId) return;
        if (_viewPage?.Invoke(page.ArtefactId, page.Url) is { } viewer) ShowPage(viewer);
        else _openUrl?.Invoke(page.Url);
    }

    void ShowPage(PageViewerViewModel viewer) {
        ClosePage();
        _pageLifetime = new CancellationTokenSource();
        PageViewer = viewer;
        _ = LoadPageAsync(viewer, _pageLifetime.Token);
    }

    static async Task LoadPageAsync(PageViewerViewModel viewer, CancellationToken ct) {
        try { await viewer.LoadAsync(ct); }
        catch (Exception ex) { Console.Error.WriteLine($"kcap: work item page load: {ex.Message}"); }
    }

    void ClosePage() {
        if (PageViewer is not { } viewer) return;
        _pageLifetime?.Cancel();
        _pageLifetime?.Dispose();
        _pageLifetime = null;
        viewer.Close();
        PageViewer = null;
    }
}
