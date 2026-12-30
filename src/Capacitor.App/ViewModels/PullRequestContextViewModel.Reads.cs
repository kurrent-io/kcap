using System.Collections.Frozen;
using Avalonia.Threading;
using Capacitor.Cli.Core.PullRequests;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

public sealed partial class PullRequestContextViewModel {
    static readonly TimeSpan ProbeEvery = TimeSpan.FromMinutes(1);
    readonly Dictionary<PullRequestSubjectDto, long> _probedAt = [];
    bool _probing;
    DateTime? _probeHeldUntil;
    long _lifecycleEpoch;
    long _pacingEpoch;
    long _listedEpoch = -1;
    bool _refreshDiscovery;
    bool _refreshPage;
    PullRequestSubjectDto? _restoredPick;
    string? _headRestartSection;
    HashSet<string>? _unifiedHeadRestarts;
    PullRequestSectionState? CurrentSection => _sections.GetValueOrDefault(SectionKey);

    void RequestRefresh(bool manual = false) {
        if (_disposed || !_foreground || _session is not { } session) return;
        if (manual) { _source.ResetSession(session); _stopped = false; _refreshDiscovery = true; _refreshPage = true; _lastOverview = null; }
        if (_stopped || HostRateLimitRetryAt > _time.GetUtcNow().UtcDateTime || _listRetryAt > _time.GetUtcNow().UtcDateTime) return;
        // A click waits out a short gap only; the poll keeps the longer one.
        if (_refreshing || _lastRefresh is { } last && _time.GetElapsedTime(last).TotalSeconds < (manual || _queuedRefresh ? 3 : 15)) {
            _queuedRefresh |= manual;
            if (manual) Notify();
            return;
        }
        // A fresh manual discovery supersedes overview/page reads using the old provider state.
        if (manual) CancelReads();
        var refresh = _refreshDiscovery;
        _refreshDiscovery = false;
        _queuedRefresh = false;
        _refreshing = true;
        _lastRefresh = _time.GetTimestamp();
        Notify();
        var worktree = _worktree;
        var reportedBranch = _branch;
        var generation = _generation;
        var skipBranchLookup = worktree is null && !_hasCustomBranchReader;
        var cacheGeneration = _snapshots?.Generation ?? 0;
        if (skipBranchLookup) _readers?.DescribeSession(session, _primaryRepo?.Invoke(), reportedBranch);
        Start(async ct => {
            var branch = reportedBranch;
            if (!skipBranchLookup) {
                var resolved = await Task.Run(() => _readBranch(worktree), ct).WaitAsync(ct).ConfigureAwait(false);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => {
                    ct.ThrowIfCancellationRequested();
                    if (_disposed || generation != _generation) throw new OperationCanceledException(ct);
                    // A reported branch can advance while the filesystem lookup is in flight.
                    branch = _worktree == worktree && _branch == reportedBranch ? resolved ?? reportedBranch : _branch;
                    _readers?.DescribeSession(session, _primaryRepo?.Invoke(), branch);
                });
            }
            var capability = await _source.DiscoverAsync(refresh, ct).ConfigureAwait(false);
            var links = capability.Kind switch {
                PullRequestCapabilityKind.Supported => await _source.ListAsync(session, ct).ConfigureAwait(false),
                PullRequestCapabilityKind.Legacy or PullRequestCapabilityKind.Unsupported => await _source.LegacyLinksAsync(session, ct).ConfigureAwait(false),
                _ => null
            };
            return () => {
                if (_worktree == worktree && _branch == reportedBranch) _branch = branch;
                _refreshing = false;
                _legacy = capability.Kind is PullRequestCapabilityKind.Legacy or PullRequestCapabilityKind.Unsupported;
                if (links is null) {
                    _listRetryAt = capability.RetryAt;
                    if (capability.Kind == PullRequestCapabilityKind.SignedOut) {
                        _snapshots?.Clear();
                        ForgetChoices(); ForgetLifecycles(); ClearProtected(); _notice = "Sign in to see pull requests.";
                    } else {
                        if (!CanReveal && !_overviewPending) EnterGrace("Couldn't discover pull request support. Retry when the server is reachable.");
                        if (!CanDisplay && !_overviewPending) _notice = "Couldn't discover pull request support. Retry when the server is reachable.";
                    }
                    return;
                }
                if (links.Kind != PullRequestReadKind.Ready || links.Data is null) {
                    _listRetryAt = links.RetryAt;
                    if (links.Kind is PullRequestReadKind.SubjectUnavailable or PullRequestReadKind.SignedOut || links.AccessFailure is "invalid" or "denied") {
                        if (links.Kind == PullRequestReadKind.SignedOut) _snapshots?.Clear();
                        // States read while the list was readable must not come back with it unread; the read budget
                        // still binds the same account.
                        ForgetChoices(); ForgetLifecycles(keepPacing: links.Kind != PullRequestReadKind.SignedOut); ClearProtected();
                        _stopped = links.Reason == "retries_stopped";
                        if (_stopped) _queuedRefresh = false;
                        _notice = _stopped ? "This session's pull requests are unavailable. Use Retry to check again."
                            : links.Kind == PullRequestReadKind.SignedOut ? "Sign in to see pull requests." : "Couldn't refresh the linked pull requests.";
                    } else {
                        if (!CanReveal && !_overviewPending) EnterGrace("Couldn't refresh the linked pull requests.");
                        if (!CanDisplay && !_overviewPending) _notice = "Couldn't refresh the linked pull requests.";
                    }
                    return;
                }
                _listRetryAt = null;
                _pollAfter = Math.Max(15, links.PollAfterSeconds);
                var linksChanged = !_hasListed || !_sessionItems.Select(PullRequestWire.Subject).ToHashSet()
                    .SetEquals(links.Data.Items.Select(PullRequestWire.Subject));
                _sessionItems.Clear();
                _sessionItems.AddRange(links.Data.Items);
                _hasListed = true;
                _listedEpoch = _lifecycleEpoch;
                ConfirmRestoredPick();
                _snapshots?.Set(session, SnapshotOf([.. links.Data.Items], _snapshots.Get(session)?.Overview), cacheGeneration);
                ApplyChoices(listed: true);
                if (linksChanged) _linksChanged?.Invoke(session);
            };
        }, () => _refreshing = false);
    }

    void RequestOverview() {
        if (_disposed || !_foreground || _legacy || _stopped || _overviewPending || _session is not { } session || _selected is not { IsAvailable: true } choice
            || ReadRetryAt > _time.GetUtcNow().UtcDateTime || _lastOverview is { } last && _time.GetElapsedTime(last).TotalSeconds < 15) return;
        _overviewPending = true;
        _lastOverview = _time.GetTimestamp();
        var cacheGeneration = _snapshots?.Generation ?? 0;
        Notify();
        Start(async ct => {
            var read = await _source.OverviewAsync(session, choice.Subject, ct).ConfigureAwait(false);
            return () => {
                if (read.Kind is PullRequestReadKind.Ready or PullRequestReadKind.Stale && read.Data is not null && AcceptAccess(read)) {
                    ValidateUnifiedOverview(read);
                    var headChanged = _overview?.HeadSha is { } old && old != read.Data.HeadSha;
                    var rollupMoved = _overview?.Checks?.Rollup != read.Data.Checks?.Rollup;
                    _overview = read.Data; _overviewRead = read;
                    var learned = Learn(choice.Subject, read.Data.Lifecycle);
                    _overviewRevealed?.Invoke(choice.Subject, read.Data);
                    if (learned) RefreshChoiceLifecycles();
                    _snapshots?.Set(session, SnapshotOf([.. _sessionItems], read), cacheGeneration);
                    _notice = "";
                    if (learned && ReconsiderDefault()) return;
                    if (_usesUnifiedReader) {
                        TrimUnifiedPageCache(ActivePageBytes);
                        _unifiedRefreshPending |= _refreshPage;
                        _unifiedChecksChanged |= rollupMoved;
                        _unifiedRenewSinglePages = true;
                        _refreshPage = false;
                        Notify();
                        ReloadUnifiedVisited();
                        return;
                    }
                    // Pending check rows can disagree with the refreshed summary.
                    var checksLive = _section == "checks" && CurrentSection is { } checks
                        && (headChanged || rollupMoved || checks.Pages.Any(page => page.Rows.Any(row => row.Outcome == "pending")));
                    // A reload would pull paginated rows out from under the reader.
                    var onePage = CurrentSection is { Pages.Count: 1, Earlier.Count: 0 };
                    var stoppedChecks = _section == "checks" && CurrentSection is { Stopped: true };
                    var reload = _refreshPage || _headRestartSection == SectionKey || checksLive || onePage || stoppedChecks;
                    if (_readerVisible && ReadsRows && (CurrentSection is null || reload)) RequestPage(null, refresh: reload);
                    else if (headChanged) _sections.Remove("checks");
                    _refreshPage = false;
                } else Fail(read);
            };
        }, () => _overviewPending = false);
    }

    void RequestPage(string? cursor, bool refresh = false, bool earlier = false) {
        if (ReadsRows) RequestPage(_section, _section == "threads" ? _resolved : null, _thread, cursor, refresh, earlier);
    }

    void RequestPage(string section, string? filter, string? thread, string? cursor, bool refresh, bool earlier) {
        if (_disposed || !_readerVisible || !CanReveal || _session is not { } session || _selected is not { } choice
            || ReadRetryAt > _time.GetUtcNow().UtcDateTime) return;
        var key = PageKey(section, filter, thread);
        if (_pageRequests.Contains(key) || !refresh && _sections.GetValueOrDefault(key) is { Stopped: true }) return;
        _pageRequests.Add(key);
        Notify();
        // Release the section's request slot before an overview can trigger its reload.
        var restartOverview = false;
        var threadsLoaded = false;
        var reloadTabbed = false;
        // A read started for the unified page keeps its head check if the reader switches back to
        // tabs before it lands, so it cannot restore rows an overview has since moved past.
        var startedUnified = _usesUnifiedReader;
        switch (section) {
            case "checks": Page<PullRequestCheckDto>(ToRow); break;
            case "reviewers": Page<PullRequestReviewerDto>(ToRow); break;
            case "reviews": Page<PullRequestReviewDto>(ToRow); break;
            case "threads": Page<PullRequestThreadDto>(ToRow); break;
            default: Page<PullRequestCommentDto>(ToRow); break;
        }
        return;

        void Page<T>(Func<T, PullRequestSubjectDto, PullRequestRow> project) where T : class => Start(async ct => {
            var started = _time.GetTimestamp();
            var read = await _source.PageAsync<T>(session, choice.Subject, section, cursor, filter, thread, ct).ConfigureAwait(false);
            return () => {
                var requestStarted = read.RequestStarted > 0 ? read.RequestStarted : started;
                if ((_usesUnifiedReader || startedUnified) && read.Subject == choice.Subject && read.AccessFailure is null
                    && read.Kind is PullRequestReadKind.Ready or PullRequestReadKind.Stale && read.Data is { } payload) {
                    // An expired read from before the latest grant must not end that grant.
                    if (CanReveal && requestStarted < _accessStarted && !read.CanReveal(_time)) {
                        reloadTabbed = !_usesUnifiedReader;
                        return;
                    }
                    if (!IsUnifiedReadCurrent(key, payload.HeadSha)) {
                        if (_usesUnifiedReader) RestartUnifiedPage();
                        else reloadTabbed = true;
                        return;
                    }
                }
                if (read.Kind is PullRequestReadKind.Ready or PullRequestReadKind.Stale && read.Data is { } page && AcceptAccess(read, fromPage: true, startedUnified)) {
                    var state = _sections.GetValueOrDefault(key) ?? new PullRequestSectionState(key);
                    if (state.Snapshot is not null && state.Snapshot != page.SnapshotId && cursor is not null) { FailProtocol(read.Reader); return; }
                    if (refresh || state.Snapshot != page.SnapshotId) { state.Pages.Clear(); state.Earlier.Clear(); }
                    var rows = page.Items.Select(item => project(item, choice.Subject)).ToArray();
                    var existing = state.Pages.FindIndex(item => item.Cursor == page.PageCursor);
                    var saved = new PullRequestSectionState.Page(page.PageCursor, page.NextCursor, rows, _time.GetTimestamp());
                    if (existing >= 0) state.Pages[existing] = saved;
                    else if (earlier) { state.Pages.Insert(0, saved); state.Earlier.Remove(page.PageCursor); }
                    else {
                        var known = state.Pages.SelectMany(p => p.Rows).Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
                        if (rows.Any(row => !known.Add(row.Id))) { FailProtocol(read.Reader); return; }
                        state.Pages.Add(saved);
                    }
                    if (_headRestartSection == key) _headRestartSection = null;
                    _unifiedHeadRestarts?.Remove(key);
                    state.Snapshot = page.SnapshotId; state.Completed = page.SnapshotCompletedAt;
                    state.Head = page.HeadSha; state.Coverage = page.Coverage;
                    state.Total = page.Total; state.Excluded = page.ExcludedByFilter; state.Stopped = false; state.Error = null;
                    state.StaleReason = read.Kind == PullRequestReadKind.Stale ? Reason(read) : null;
                    _sections[key] = state;
                    EnforcePageBudget(state, saved, earlier);
                    state.Next = state.Pages.LastOrDefault()?.Next;
                    _notice = "";
                    threadsLoaded = section == "threads";
                } else if (_usesUnifiedReader && read is { Kind: PullRequestReadKind.Restart, Reason: "head_changed" }) {
                    RestartUnifiedPage();
                } else if (read is { Kind: PullRequestReadKind.Restart, Reason: "head_changed" } && _headRestartSection is null) {
                    // Retry once. An overview on the old head could bounce back here.
                    _headRestartSection = key;
                    if (_sections.TryGetValue(key, out var state)) state.Stopped = true;
                    _lastOverview = null;
                    restartOverview = true;
                } else if (read is { Kind: PullRequestReadKind.Restart, Reason: not ("identity_changed" or "integration_changed") }) {
                    var state = _sections.GetValueOrDefault(key) ?? new PullRequestSectionState(key);
                    state.Stopped = true; state.Error = read.Reason == "head_changed" ? "Catching up with a new commit." : "This snapshot can no longer load pages. Refresh to start again.";
                    _sections[key] = state;
                } else if (!IsGlobalPageFailure(read) && (_usesUnifiedReader || startedUnified) && read.Subject == choice.Subject) {
                    RememberRetry(read);
                    if (_usesUnifiedReader && CanDisplay) {
                        var state = _sections.GetValueOrDefault(key) ?? new PullRequestSectionState(key);
                        state.Stopped = false;
                        state.Error = Reason(read);
                        _sections[key] = state;
                    } else if (!_usesUnifiedReader && CanReveal && requestStarted < _accessStarted) {
                        reloadTabbed = true;
                    } else Fail(read);
                } else Fail(read);
            };
        }, () => {
            _pageRequests.Remove(key);
            if (restartOverview) RequestOverview();
            if (reloadTabbed && !_usesUnifiedReader && _readerVisible && ReadsRows && SectionKey == key) RequestPage(null, refresh: true);
            if (threadsLoaded && _usesUnifiedReader) {
                Notify();
                _unifiedPage?.LoadUnloadedReplies();
            }
        });

        void RestartUnifiedPage() {
            var retry = (_unifiedHeadRestarts ??= new(StringComparer.Ordinal)).Add(key);
            _sections[key] = new(key) {
                Head = _overview?.HeadSha,
                Stopped = !retry,
                Error = retry ? "Updating for a new commit…" : "This section is waiting for the current commit. Refresh to try again.",
            };
            if (!retry) return;
            _lastOverview = null;
            restartOverview = true;
        }
    }
    void EnforcePageBudget(PullRequestSectionState state, PullRequestSectionState.Page newest, bool earlier) {
        while (state.Pages.Count > 8) {
            var evict = earlier ? state.Pages.Last(page => !ReferenceEquals(page, newest)) : state.Pages.First(page => !ReferenceEquals(page, newest));
            Evict(state, evict, rememberEarlier: !earlier);
        }
        while (ActivePageBytes > PageCacheBudget) {
            var empty = _sections.Values.FirstOrDefault(section => section.Key != SectionKey && section.Pages.Count == 0);
            if (empty is not null) { _sections.Remove(empty.Key); continue; }
            var candidates = _sections.Values.Where(section => section.Pages.Count > 0)
                .Select(section => (Section: section, Page: section.Pages[0]))
                .Where(item => !ReferenceEquals(item.Page, newest)).OrderBy(item => item.Section.Key == SectionKey).ThenBy(item => item.Page.Touched).ToArray();
            if (candidates.Length == 0) break;
            var evict = candidates[0]; Evict(evict.Section, evict.Page, rememberEarlier: true);
        }
        if (_usesUnifiedReader) TrimUnifiedPageCache(ActivePageBytes);
    }
    internal const long PageCacheBudget = 32 * 1024 * 1024;
    long ActivePageBytes => _sections.Values.Sum(section => section.Bytes) + 2L * (_overview?.Description?.Length ?? 0);
    static void Evict(PullRequestSectionState section, PullRequestSectionState.Page page, bool rememberEarlier) {
        section.Pages.Remove(page);
        if (rememberEarlier) {
            if (section.Earlier.Count >= 5000) section.Earlier.RemoveAt(0);
            section.Earlier.Add(page.Cursor);
        }
    }
    static bool IsGlobalPageFailure<T>(PullRequestRead<T> read) where T : class =>
        read.Kind is PullRequestReadKind.SignedOut or PullRequestReadKind.SubjectUnavailable or PullRequestReadKind.InvalidProtocol
        || read.AccessFailure is "invalid" or "denied"
        || read is { Kind: PullRequestReadKind.Restart, Reason: "identity_changed" or "integration_changed" }
        || read.Reason is "no_reader" or "github_not_linked" or "github_access_denied" or "disabled"
            or "not_configured" or "integration_capability_unavailable" or "not_found"
            or "tool_signed_out" or "tool_denied";

    void Fail<T>(PullRequestRead<T> read) where T : class {
        RememberRetry(read);
        var reason = Reason(read);
        // Access loss invalidates peer reads too; a late page must not reopen protected content.
        if (read is { Kind: PullRequestReadKind.Restart, Reason: "identity_changed" or "integration_changed" } || read.Reason == "no_reader") { ResetUnifiedReader(); CancelReads(); ClearProtected(); ForgetOverview(); }
        else if (read.AccessFailure == "transient" || read.Kind is PullRequestReadKind.Ready or PullRequestReadKind.Stale
            || read.AccessFailure is null && read.Reason is "timeout" or "provider_unavailable" or "rate_limited" or "budget_exhausted" or "capacity_exhausted") {
            EnterGrace(reason);
            if (_grace) return;
        }
        else { ResetUnifiedReader(); CancelReads(); ClearProtected(); ForgetOverview(); }
        SetNotice(reason);
    }
    /// A session reopened shows its last list at once, and its overview only while that read's
    /// access still stands; the refresh that follows replaces both.
    void Seed(PullRequestSnapshot snapshot) {
        foreach (var subject in snapshot.Merged) _lifecycles[subject] = "merged";
        _sessionItems.AddRange(snapshot.Links);
        if (_requestedSubject is null && snapshot.Picked is { } picked && snapshot.Links.Any(link => PullRequestWire.Subject(link) == picked))
            _requestedSubject = _restoredPick = picked;
        _hasListed = true;
        ApplyChoices(listed: true);
        ShowLastOverview();
    }
    void ShowLastOverview() {
        if (_session is not { } session || _snapshots?.Get(session)?.Overview is not { Data: { } overview } read || !AcceptAccess(read)) return;
        ValidateUnifiedOverview(read);
        _overview = overview; _overviewRead = read;
        Notify();
    }
    /// A session switch rebuilds the pane, so the pick and the merges it learned live here: without
    /// them a return re-picks the newest PR and walks off a merged one again. Closed is left out
    /// because a closed PR can reopen while the session is away.
    PullRequestSnapshot SnapshotOf(IReadOnlyList<PullRequestLinkDto> links, PullRequestRead<PullRequestOverviewDto>? overview) {
        var merged = _lifecycles.Where(pair => pair.Value == "merged").Select(pair => pair.Key).ToArray();
        return new(links, _explicitSelection ? _selected?.Subject : null,
            merged.Length == 0 ? FrozenSet<PullRequestSubjectDto>.Empty : merged.ToFrozenSet(), overview);
    }
    /// The snapshot's links predate the return, so a restored pick answers to the first fresh list:
    /// unlinked since, it gives way to the default rather than staying as unavailable the way a pick
    /// made in this pane does.
    void ConfirmRestoredPick() {
        if (_restoredPick is not { } restored) return;
        _restoredPick = null;
        if ((_selected?.Subject ?? _requestedSubject) != restored || _sessionItems.Any(link => PullRequestWire.Subject(link) == restored)) return;
        _explicitSelection = false;
        _requestedSubject = null;
    }
    void RememberPick() {
        if (_session is not { } session || _snapshots is null) return;
        var generation = _snapshots.Generation;
        if (_snapshots.Get(session) is { } snapshot) _snapshots.Set(session, SnapshotOf(snapshot.Links, snapshot.Overview), generation);
    }
    void ForgetOverview() {
        if (_session is { } session && _snapshots?.Get(session) is { Overview: not null } snapshot)
            _snapshots.Set(session, snapshot with { Overview = null }, _snapshots.Generation);
    }
    void ApplyChoices(bool listed) {
        if (_selected is null) ApplyRequestedSubject();
        var incoming = _sessionItems.Select(link => WithKnownLifecycle(new PullRequestChoice(link))).ToList();
        var previous = _selected?.Subject;
        var selected = _explicitSelection ? incoming.FirstOrDefault(choice => choice.Subject == previous) : null;
        if (_explicitSelection && selected is null && _selected is not null) {
            selected = _selected with { IsAvailable = false };
            incoming.Insert(0, selected);
        }
        selected ??= DefaultChoice(incoming);
        _updatingChoices = true;
        try {
            if (!_choices.SequenceEqual(incoming)) { _choices.Clear(); _choices.AddRange(incoming); }
        } finally { _updatingChoices = false; }
        if (previous != selected?.Subject) Select(selected, explicitSelection: _explicitSelection);
        else { _selected = selected; this.RaisePropertyChanged(nameof(Selected)); }
        if (listed) {
            _requestedSubject = null;
            if (selected is { IsAvailable: false }) {
                CancelReads(); ClearProtected(); SetNotice("This pull request is no longer linked or visible. Select another PR or retry.");
            }
            else if (selected is null) { ClearProtected(); SetNotice(NoPullRequestsNote); }
            else if (_legacy) { ClearProtected(); SetNotice("Open on GitHub. Native PR reading requires a compatible server and app."); }
            else {
                if (_notice == NoPullRequestsNote) _notice = "";
                RequestOverview();
            }
        }
        Notify();
    }
    /// The PR a user most likely wants without asking: one not known to be merged or closed, in
    /// the primary repository, on the checked-out branch, the newest. An unknown lifecycle ranks
    /// as open until its overview says otherwise.
    PullRequestChoice? DefaultChoice(IEnumerable<PullRequestChoice> choices) {
        var primary = _primaryRepo?.Invoke()?.RepoHash;
        return choices
            .Where(choice => choice.IsAvailable)
            .OrderBy(IsSettled)
            .ThenByDescending(choice => primary is not null && choice.Link.RepoHash == primary)
            .ThenByDescending(choice => _branch is not null && choice.Link.HeadRef == _branch)
            .ThenByDescending(choice => choice.Link.Number)
            .FirstOrDefault();
    }
    /// An overview the card has read is fresher than the list row it was chosen from, which waits
    /// for the next list refresh.
    bool IsSettled(PullRequestChoice choice) => LifecycleOf(choice) is "merged" or "closed";
    string? LifecycleOf(PullRequestChoice choice) => Freshest(_lifecycles.GetValueOrDefault(choice.Subject), choice.Link.Lifecycle);
    /// A read is fresher than the list row, except that a merge, which nothing undoes, wins from either source.
    static string? Freshest(string? read, string? listed) => read is null || listed == "merged" ? listed : read;
    PullRequestChoice WithKnownLifecycle(PullRequestChoice choice) => choice with { KnownLifecycle = LifecycleOf(choice) };
    /// Replaces in place each choice whose status changed, so an open list keeps its items and the selection.
    void RefreshChoiceLifecycles() {
        _updatingChoices = true;
        try {
            for (var i = 0; i < _choices.Count; i++) {
                var updated = WithKnownLifecycle(_choices[i]);
                if (updated == _choices[i]) continue;
                _choices[i] = updated;
                if (_selected?.Subject == updated.Subject) _selected = updated;
            }
        } finally { _updatingChoices = false; }
        this.RaisePropertyChanged(nameof(Selected));
    }
    internal bool IsProbing => _probing;
    internal bool HasPendingReads => _tasks.Count != 0;
    /// A list row's lifecycle can lag a merge by minutes, so opening the list reads every other choice's,
    /// at most once a minute each and never on a host cooling down. The selected one has its own overview poll,
    /// and a merged one stays merged.
    public void ProbeChoices() {
        var utcNow = _time.GetUtcNow().UtcDateTime;
        // Only links this account's own list read admitted are probed, not ones restored or left from before a reset.
        if (_disposed || _legacy || _stopped || _probing || _session is not { } session || _listedEpoch != _lifecycleEpoch
            || ProbesHeld(utcNow)) return;
        var due = _choices.Select(choice => choice.Subject).Distinct().Where(ProbeDue).ToList();
        if (due.Count == 0) return;
        _probing = true;
        var (epoch, pacing) = (_lifecycleEpoch, _pacingEpoch);
        Start(async ct => {
            foreach (var subject in due) {
                if (ct.IsCancellationRequested) break;
                // The read starts in the same UI callback that admits it, so a cancel raised on the UI thread cannot
                // land between the check and the start.
                Task<PullRequestRead<PullRequestOverviewDto>>? reading = null;
                await OnUiAsync(() => {
                    // A refresh since the batch began can have unlinked, merged or already read this subject.
                    if (ct.IsCancellationRequested || _lifecycleEpoch != epoch || _pacingEpoch != pacing || _legacy
                        || ProbesHeld(_time.GetUtcNow().UtcDateTime) || !ProbeDue(subject)) return;
                    _probedAt[subject] = _time.GetTimestamp();
                    try { reading = _source.OverviewAsync(session, subject, ct); }
                    catch (Exception failure) { reading = Task.FromException<PullRequestRead<PullRequestOverviewDto>>(failure); }
                }).ConfigureAwait(false);
                if (reading is null) continue;
                PullRequestRead<PullRequestOverviewDto> overview;
                // A background read's failure must not reach Start's handler, which clears the selected PR's content.
                try { overview = await reading.ConfigureAwait(false); }
                catch (Exception) when (!ct.IsCancellationRequested) { break; }
                // A retry time, even on a read that carried data, is the read budget: no probe until it passes.
                var refused = overview.RetryAt > _time.GetUtcNow().UtcDateTime;
                await OnUiAsync(() => {
                    if (refused && _pacingEpoch == pacing) {
                        if (!(_probeHeldUntil > overview.RetryAt)) _probeHeldUntil = overview.RetryAt;
                        RememberHostRateLimit(overview);
                    }
                    // The selected PR's own reader owns its state, including a denial or restart since this read began.
                    if (_lifecycleEpoch == epoch && subject != _selected?.Subject && overview.CanReveal(_time)
                        && overview.Kind is PullRequestReadKind.Ready or PullRequestReadKind.Stale
                        && overview.Data is { } data) {
                        _overviewRevealed?.Invoke(subject, data);
                        if (!Learn(subject, data.Lifecycle)) return;
                        if (data.Lifecycle == "merged") RememberPick();
                        RefreshChoiceLifecycles();
                    }
                }).ConfigureAwait(false);
                if (refused) break;
            }
            return () => { };
        }, () => _probing = false);

        // Outcomes apply as they land rather than with the batch, so a selection change that cancels the rest cannot
        // make a finished read repeat. A lifecycle reset drops what was read; the pacing goes only with a session or
        // account change, and a host's rate limit outlives both.
        Task OnUiAsync(Action apply) => Dispatcher.UIThread.InvokeAsync(() => { if (!_disposed) apply(); }).GetTask();
    }
    bool ProbeDue(PullRequestSubjectDto subject) =>
        subject != _selected?.Subject && _choices.FirstOrDefault(choice => choice.Subject == subject) is { IsAvailable: true } choice
        && LifecycleOf(choice) != "merged"
        && !(_probedAt.TryGetValue(subject, out var at) && _time.GetElapsedTime(at) < ProbeEvery)
        && !HostCoolingDown(subject);
    bool ProbesHeld(DateTime utcNow) => ReadRetryAt > utcNow || _listRetryAt > utcNow || _probeHeldUntil > utcNow;
    bool HostCoolingDown(PullRequestSubjectDto subject) =>
        _rateLimits.TryGetValue(RateLimitKey(subject), out var until) && until > _time.GetUtcNow().UtcDateTime;
    /// keepPacing is for a session losing its list: what it read is retired, but its read budget still binds.
    void ForgetLifecycles(bool keepPacing = false) {
        _lifecycles.Clear();
        _lifecycleEpoch++;
        if (keepPacing) return;
        _probedAt.Clear(); _probeHeldUntil = null;
        _pacingEpoch++;
    }
    /// True when the subject's lifecycle is new or has changed.
    bool Learn(PullRequestSubjectDto subject, string? lifecycle) {
        // A merge is terminal, so a read that began before it and lands after cannot undo it.
        if (lifecycle is null || _lifecycles.GetValueOrDefault(subject) == "merged") return false;
        var changed = _lifecycles.GetValueOrDefault(subject) != lifecycle;
        _lifecycles[subject] = lifecycle;
        return changed;
    }
    /// A default whose overview says merged hands over to the next candidate; an explicit choice
    /// is never moved.
    bool ReconsiderDefault() {
        if (_explicitSelection) return false;
        var best = DefaultChoice(_choices);
        if (best is null || best.Subject == _selected?.Subject) return false;
        Select(best);
        return true;
    }
    void ForgetChoices() {
        if (_session is { } session) _snapshots?.Forget(session);
        if (_explicitSelection && _selected is not null) _requestedSubject = _selected.Subject;
        ResetUnifiedReader();
        CancelReads(); _choices.Clear(); _sessionItems.Clear(); _selected = null;
    }
    void FailProtocol(string? reader) {
        CancelReads();
        ClearProtected();
        ForgetOverview();
        SetNotice(reader is null ? "The server returned an inconsistent PR response. Retry after updating the server and app."
            : $"{reader} returned an inconsistent PR response. Refresh to reload it.");
    }
}
