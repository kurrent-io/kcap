using System.Collections.Frozen;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.PullRequests;
using Capacitor.App.ViewModels.GroupChats;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// One session row of the rail, retaining commands and bindings across directory revisions.
public sealed class RailSessionViewModel : ReactiveObject, IDisposable {
    public const string TerminalTooltip = "Started in a terminal, not hosted by a daemon";
    public const string AttachedLabel = AttachedAgentCopy.SteeredSession;
    public const string AttachedTooltip = AttachedAgentCopy.SteeredSessionTip;

    public string Id { get; }
    public string Key { get; }
    public DateTime CreatedAt { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// The server's last activity for a listed session; null for a row only a daemon knows.
    public DateTime? LastActivityAt { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? CheckoutPath { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// Null when the row has no title, in which case the chips line stands alone as the row.
    public string? Primary { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool HasTitle { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string DisplayTitle => Primary
        ?? (IsStarting ? LaunchStages.Label(_launchStage)
            : HasVendor ? HostedHarnessCatalog.LabelFor(Vendor)
            : "Session");
    public string SessionAccessibleName => Primary ?? (HasVendor ? Vendor : "Session");
    public string Vendor { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public bool HasVendor { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// A group chat host's participants' vendors other than its own, in order; empty on every other row.
    public IReadOnlyList<string> ParticipantVendors { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = [];
    public IReadOnlyList<string> ShownParticipantVendors => [.. ParticipantVendors.Take(MaxParticipantGlyphs)];
    public string? ParticipantOverflow =>
        ParticipantVendors.Count > MaxParticipantGlyphs ? $"+{ParticipantVendors.Count - MaxParticipantGlyphs}" : null;
    public bool HasParticipants => ParticipantVendors.Count > 0;
    const int MaxParticipantGlyphs = 3;
    public string? Model { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string Meta { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public string CompactAge { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public string CompactSubtleMeta { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public string Tooltip => MachineBadge is { Length: > 0 } machine
        ? $"{Status.Tip}\n\nMachine · remote daemon\n{machine}" : Status.Tip;
    /// The daemon name badge for a remote row; null for a local one.
    public string? MachineBadge { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string MachineLabel => $"on {MachineBadge}";
    public string MachineTooltip => $"This session runs on the remote daemon ‘{MachineBadge}’.";
    public bool IsRemote { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// A session the server lists with no daemon row behind it.
    public bool IsServer { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// A live server row no daemon hosts: started in a terminal.
    public bool IsTerminalSession { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// A session a daemon steers: labelled as one, never as an agent a daemon hosts.
    public bool IsAttached { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool IsEnded { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// Up to two initials of the owner's name, for a row that is not the signed-in user's.
    public string? OwnerInitials { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? OwnerAvatarUrl { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool ShowsOwner { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? OwnerName { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string OwnerTooltip { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public string RepoLabel { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    readonly ObservableAsPropertyHelper<bool>? _showsRepo;
    /// The repository name moves onto the row when the groups no longer say it.
    public bool ShowsRepo => _showsRepo?.Value ?? false;
    /// A launch the daemon has not published yet: Meta carries its stage instead of an age.
    public bool IsStarting { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public AgentRow Row => _row.Value;
    public ReactiveCommand<Unit, Unit> OpenCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenPullRequestCommand { get; }
    public ReactiveCommand<RailPullRequestMenuItem, Unit> OpenPullRequestChoiceCommand { get; }
    RailPullRequestSummary? _pullRequest;
    public RailPullRequestSummary? PullRequest => _pullRequest;
    public string PullRequestLabel => PullRequest?.Label ?? "";
    public string PullRequestShortLabel => PullRequest?.ShortLabel ?? "";
    public PullRequestStatus? PullRequestStatus => PullRequest?.Status;
    public bool HasPullRequestLifecycle => PullRequest?.HasLifecycle == true;
    public bool HasMultiplePullRequests => PullRequest?.Count > 1;
    public KcapTip? LinkedPullRequestTip => PullRequest switch {
        { Count: 1 } summary => SinglePullRequestTip(summary.MenuItems[0]),
        { Count: > 1 } summary => new(summary.Description,
            Details: KcapTipDetail.Present(KcapTipDetail.Field("Linked session", Primary))),
        _ => null,
    };
    KcapTip SinglePullRequestTip(RailPullRequestMenuItem item) => KcapTip.PullRequest(
        item.Subject.Number, item.Title, item.Status, item.Repository, KcapTipDetail.Field("Linked session", Primary));

    public bool HasPullRequest => PullRequest is not null;
    public string PullRequestAccessibleName => $"{(HasMultiplePullRequests ? "Choose from" : "Open")} {PullRequestLabel}{(HasPullRequestLifecycle ? $", {PullRequest?.Lifecycle}" : "")} for {Primary ?? Vendor}";
    /// The right-click menu's items; each disables itself on a row it cannot act on.
    public bool HasMenu { get; private set; }
    public ReactiveCommand<Unit, Unit> RenameCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> MakePrivateCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> DeleteCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> TerminateCommand { get; private set; } = null!;
    public string TerminateLabel => IsAttached ? AttachedAgentCopy.DisconnectSteering : "Terminate";
    readonly ObservableAsPropertyHelper<bool> _isSelected;
    public bool IsSelected => _isSelected.Value;

    readonly ObservableAsPropertyHelper<AgentStatusPresentation> _status;
    public AgentStatusPresentation Status => _status.Value;

    readonly ObservableAsPropertyHelper<string?> _wakeUpTip;
    /// The pending wake-up's line, as the status tooltip also carries it; null without one.
    public string? WakeUpTip => _wakeUpTip.Value;

    readonly ObservableAsPropertyHelper<bool> _hasWakeUp;
    public bool HasWakeUp => _hasWakeUp.Value;

    /// Background work still running beside the status, null when none; a live row only.
    public string? RunningSubagentsTip { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool HasRunningSubagents { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? RunningCommandsTip { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool HasRunningCommands { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// What a remote or server row says while the server lane is down: it cannot update, so it is
    /// the last state the server reported. The window's connection notice says how to reconnect.
    public const string LaneStaleNote = "Not connected to the server, so this is the last known state";

    readonly ObservableAsPropertyHelper<bool> _isLaneStale;
    /// A remote or server row while the server lane is not connected; a local row never is.
    public bool IsLaneStale => _isLaneStale.Value;
    readonly ObservableAsPropertyHelper<string?> _laneNote;
    public string? LaneNote => _laneNote.Value;

    readonly ObservableAsPropertyHelper<string> _rowAccessibleName;
    /// The row's name, with any state that changes what the row's facts are worth: a stale status
    /// and a lane that cannot update it.
    public string RowAccessibleName => _rowAccessibleName.Value;

    readonly CompositeDisposable _disposables = new();
    readonly BehaviorSubject<AgentRow> _row;
    readonly TimeProvider _time;
    string? _launchStage;
    RailSort _sort = RailSort.LastUpdated;
    RunningWork _work;

    public RailSessionViewModel(
            AgentRow row, IObservable<string?> selectedSessionKey,
            IObservable<IReadOnlySet<string>> agentsWithPending, IObservable<bool> remoteStale,
            Action<string> openLocal, Action<string> openRemote, TimeProvider time,
            IObservable<IReadOnlySet<string>>? agentsAwaitingAnswer = null,
            IObservable<IReadOnlyDictionary<string, RunningWork>>? agentsRunningWork = null,
            IObservable<IReadOnlyDictionary<string, RailPullRequestSummary>>? pullRequests = null,
            IObservable<bool>? localOnAppServer = null, Action<string, AgentOrigin, PullRequestSubjectDto?>? openPullRequest = null,
            IObservable<Unit>? ageTicks = null,
            Action<string>? openServer = null, IObservable<RailGrouping>? grouping = null,
            IRailSessionActions? sessionActions = null,
            IObservable<SessionModelCatalog>? models = null,
            IObservable<IReadOnlyDictionary<string, SessionWakeUps>>? wakeUps = null,
            IObservable<RailSort>? sort = null) {
        _time = time;
        _row = new BehaviorSubject<AgentRow>(row).DisposeWith(_disposables);
        Id = row.Id;
        Key = row.Key;
        UpdateFields(row);
        ageTicks?.Subscribe(_ => RefreshAge()).DisposeWith(_disposables);
        sort?.DistinctUntilChanged().Subscribe(next => {
            _sort = next;
            RefreshAge();
        }).DisposeWith(_disposables);
        (pullRequests ?? Observable.Return<IReadOnlyDictionary<string, RailPullRequestSummary>>(
                FrozenDictionary<string, RailPullRequestSummary>.Empty))
            .CombineLatest(localOnAppServer ?? Observable.Return(true), _row, (map, localReadable, current) =>
                current.SessionId is { Length: > 0 } sid && (current.Origin != AgentOrigin.Local || localReadable)
                    ? map.GetValueOrDefault(sid) : null)
            .DistinctUntilChanged()
            .Subscribe(summary => {
                this.RaiseAndSetIfChanged(ref _pullRequest, summary, nameof(PullRequest));
                this.RaisePropertyChanged(nameof(PullRequestLabel));
                this.RaisePropertyChanged(nameof(PullRequestShortLabel));
                this.RaisePropertyChanged(nameof(PullRequestStatus));
                this.RaisePropertyChanged(nameof(HasPullRequestLifecycle));
                this.RaisePropertyChanged(nameof(HasMultiplePullRequests));
                this.RaisePropertyChanged(nameof(LinkedPullRequestTip));
                this.RaisePropertyChanged(nameof(HasPullRequest));
                this.RaisePropertyChanged(nameof(HasSimplifiedSubline));
                this.RaisePropertyChanged(nameof(ShowsInlinePullRequest));
                this.RaisePropertyChanged(nameof(PullRequestAccessibleName));
            }).DisposeWith(_disposables);
        // Pending launches open a local workspace; publication must keep that row selected.
        var selectionKey = row.Origin == AgentOrigin.Pending ? $"local:{row.Id}" : row.Key;
        _isSelected = selectedSessionKey.Select(sel => sel == selectionKey)
            .ToProperty(this, x => x.IsSelected, initialValue: false)
            .DisposeWith(_disposables);

        var answering = agentsAwaitingAnswer ?? Observable.Return<IReadOnlySet<string>>(FrozenSet<string>.Empty);
        var work = agentsRunningWork ?? Observable.Return<IReadOnlyDictionary<string, RunningWork>>(FrozenDictionary<string, RunningWork>.Empty);
        _row.CombineLatest(work, (current, running) => running.GetValueOrDefault(current.Key))
            .DistinctUntilChanged()
            .Subscribe(next => {
                _work = next;
                RefreshMeta();
            }).DisposeWith(_disposables);
        var catalog = models?.ObserveOn(RxSchedulers.MainThreadScheduler) ?? Observable.Return(SessionModelCatalog.Empty);
        // The age ticks move "in 4m" along; the fact changes at most once a minute.
        var wakeUpFact = _row.CombineLatest(
                wakeUps ?? Observable.Return<IReadOnlyDictionary<string, SessionWakeUps>>(FrozenDictionary<string, SessionWakeUps>.Empty),
                localOnAppServer ?? Observable.Return(true),
                (ageTicks ?? Observable.Empty<Unit>()).StartWith(Unit.Default),
                (current, map, localReadable, _) => current.SessionId is { Length: > 0 } sid && (current.Origin != AgentOrigin.Local || localReadable)
                    ? WakeUpText.Fact(map.GetValueOrDefault(sid), time) : null)
            .DistinctUntilChanged()
            .Replay(1).RefCount();
        _wakeUpTip = wakeUpFact.ToProperty(this, x => x.WakeUpTip, initialValue: null).DisposeWith(_disposables);
        _hasWakeUp = wakeUpFact.Select(fact => fact is not null).ToProperty(this, x => x.HasWakeUp, initialValue: false).DisposeWith(_disposables);
        _status = _row.CombineLatest(agentsWithPending, answering, work, catalog, wakeUpFact,
                (current, pending, asked, running, labels, fact) => (Row: current, Pending: pending.Contains(current.Id), Asked: asked.Contains(current.Id),
                    Work: running.GetValueOrDefault(current.Key), Model: labels.LabelFor(current), WakeUp: fact))
            .DistinctUntilChanged()
            .Select(state => SessionStatusDots.ForRow(state.Row, state.Pending, state.Asked, state.Work, state.Model, state.WakeUp))
            .ToProperty(this, x => x.Status, initialValue: SessionStatusDots.ForRow(row, pending: false))
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.Status, x => x.HasWakeUp, (_, _) => Unit.Default)
            .Subscribe(_ => {
                this.RaisePropertyChanged(nameof(ShowsActiveStatus));
                this.RaisePropertyChanged(nameof(HasSimplifiedSubline));
                this.RaisePropertyChanged(nameof(ShowsInlinePullRequest));
            })
            .DisposeWith(_disposables);

        _isLaneStale = _row.CombineLatest(remoteStale, (current, laneStale) =>
                current.Origin is AgentOrigin.Remote or AgentOrigin.Server && laneStale)
            .ToProperty(this, x => x.IsLaneStale, initialValue: false)
            .DisposeWith(_disposables);
        _laneNote = this.WhenAnyValue(x => x.IsLaneStale).Select(stale => stale ? LaneStaleNote : null)
            .ToProperty(this, x => x.LaneNote, initialValue: null)
            .DisposeWith(_disposables);

        _rowAccessibleName = this.WhenAnyValue(x => x.SessionAccessibleName, x => x.Status, x => x.IsLaneStale, x => x.ParticipantVendors, RowName)
            .ToProperty(this, x => x.RowAccessibleName, initialValue: SessionAccessibleName)
            .DisposeWith(_disposables);

        _showsRepo = (grouping ?? Observable.Return(RailGrouping.Repository)).CombineLatest(_row, (mode, current) =>
                mode != RailGrouping.Repository && current.RepoGroupLabel is { Length: > 0 } label && label != RepoIdentity.NoRepository.Label)
            .ToProperty(this, x => x.ShowsRepo, initialValue: false)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.ShowsRepo)
            .Subscribe(_ => RefreshMeta())
            .DisposeWith(_disposables);

        OpenCommand = ReactiveCommand.Create(() => {
            if (IsServer) openServer?.Invoke(row.Id);
            else (IsRemote ? openRemote : openLocal)(row.Id);
        });
        _disposables.Add(OpenCommand);
        OpenPullRequestCommand = ReactiveCommand.Create(() => {
            if (HasPullRequest && !HasMultiplePullRequests)
                openPullRequest?.Invoke(Id, Origin(), PullRequest!.Subject);
        });
        _disposables.Add(OpenPullRequestCommand);
        OpenPullRequestChoiceCommand = ReactiveCommand.Create<RailPullRequestMenuItem>(item => {
            if (PullRequest?.MenuItems.Any(current => current.Subject == item.Subject) == true)
                openPullRequest?.Invoke(Id, Origin(), item.Subject);
        });
        _disposables.Add(OpenPullRequestChoiceCommand);
        BuildMenu(sessionActions);
    }

    void BuildMenu(IRailSessionActions? actions) {
        HasMenu = actions is not null;
        var owned = _row.Select(r => actions is not null && RailSessionActions.OwnsSession(r));
        var running = _row.Select(r => actions is not null && RailSessionActions.CanTerminate(r));
        var deletable = _row.Select(r => actions is not null && RailSessionActions.CanDelete(r));
        RenameCommand = ReactiveCommand.Create(() => actions?.Rename(_row.Value), owned).DisposeWith(_disposables);
        MakePrivateCommand = ReactiveCommand.CreateFromTask(
            () => actions?.MakePrivateAsync(_row.Value, SessionAccessibleName) ?? Task.CompletedTask, owned).DisposeWith(_disposables);
        DeleteCommand = ReactiveCommand.CreateFromTask(
            () => actions?.DeleteAsync(_row.Value, SessionAccessibleName) ?? Task.CompletedTask, deletable).DisposeWith(_disposables);
        TerminateCommand = ReactiveCommand.Create(() => actions?.Terminate(_row.Value, SessionAccessibleName), running).DisposeWith(_disposables);
    }

    static string RowName(string name, AgentStatusPresentation status, bool laneStale, IReadOnlyList<string> participants) {
        var parts = new List<string> { name };
        if (status.Kind == AgentStatusKind.Stale) parts.Add($"{status.Label}: {status.AccessibleName}");
        if (laneStale) parts.Add(LaneStaleNote);
        if (participants.Count > 0) parts.Add($"with {string.Join(", ", participants.Select(HostedHarnessCatalog.LabelFor))}");
        return string.Join(", ", parts);
    }

    internal static IReadOnlyList<string> ParticipantVendorsOf(AgentRow row) =>
        row.GroupChat is { } group && GroupChatKeeper.Keeps(group)
            ? [.. group.ParticipantVendors.Where(v => !string.Equals(v, row.Vendor, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)]
            : [];

    AgentOrigin Origin() => IsServer ? AgentOrigin.Server : IsRemote ? AgentOrigin.Remote : AgentOrigin.Local;

    internal void Update(AgentRow row) {
        UpdateFields(row);
        _row.OnNext(row);
    }

    void UpdateFields(AgentRow row) {
        var oldPrimary = Primary;
        var oldVendor = Vendor;
        var oldMachine = MachineBadge;
        var oldStarting = IsStarting;
        var oldStage = _launchStage;
        CreatedAt = row.CreatedAt;
        LastActivityAt = row.LastActivityAt;
        CheckoutPath = (row.WorkLocation == WorkLocationText.Borrowed ? row.BorrowedFrom : row.WorktreePath) ?? row.RepoPath;
        Primary = string.IsNullOrEmpty(row.Title) ? null : row.Title;
        HasTitle = Primary is not null;
        Vendor = row.Vendor;
        HasVendor = !string.IsNullOrEmpty(row.Vendor);
        var participants = ParticipantVendorsOf(row);
        if (!participants.SequenceEqual(ParticipantVendors, StringComparer.OrdinalIgnoreCase)) {
            ParticipantVendors = participants;
            this.RaisePropertyChanged(nameof(ShownParticipantVendors));
            this.RaisePropertyChanged(nameof(ParticipantOverflow));
            this.RaisePropertyChanged(nameof(HasParticipants));
        }
        Model = string.IsNullOrEmpty(row.Model) ? null : row.Model;
        IsStarting = row.Origin == AgentOrigin.Pending;
        _launchStage = row.LaunchStage;
        IsServer = row.Origin == AgentOrigin.Server;
        IsTerminalSession = row.IsTerminalSession;
        IsAttached = row.IsAttached;
        IsEnded = row.IsEndedSession;
        OwnerInitials = Initials(row.OwnerName);
        var avatar = string.IsNullOrEmpty(row.OwnerAvatarUrl) ? null : row.OwnerAvatarUrl;
        ShowsOwner = (OwnerInitials is not null || avatar is not null) && row.OwnerIsViewer != true;
        // A hidden badge's avatar still fetches, so only a shown one gets the URL.
        OwnerAvatarUrl = ShowsOwner ? avatar : null;
        OwnerName = string.IsNullOrWhiteSpace(row.OwnerName) ? null : row.OwnerName;
        OwnerTooltip = row.OwnerName is { Length: > 0 } owner ? $"{owner}\nOwner" : "";
        RepoLabel = row.RepoGroupLabel;
        MachineBadge = row.MachineBadge;
        IsRemote = row.Origin == AgentOrigin.Remote;
        RefreshMeta(row);

        if (oldPrimary != Primary || oldVendor != Vendor || oldStarting != IsStarting || oldStage != _launchStage) {
            this.RaisePropertyChanged(nameof(DisplayTitle));
            this.RaisePropertyChanged(nameof(SessionAccessibleName));
            this.RaisePropertyChanged(nameof(LinkedPullRequestTip));
            this.RaisePropertyChanged(nameof(PullRequestAccessibleName));
        }
        if (oldMachine != MachineBadge) {
            this.RaisePropertyChanged(nameof(MachineLabel));
            this.RaisePropertyChanged(nameof(MachineTooltip));
            this.RaisePropertyChanged(nameof(Tooltip));
        }
    }

    public bool ShowsActiveStatus => Status is { HasLabel: true, IsDone: false };

    public bool HasSimplifiedSubline => ShowsActiveStatus || HasWakeUp || HasRunningSubagents || HasRunningCommands
        || !string.IsNullOrEmpty(CompactSubtleMeta);

    public bool ShowsInlinePullRequest => HasPullRequest && !HasSimplifiedSubline;

    void RefreshMeta() => RefreshMeta(_row.Value);

    void RefreshMeta(AgentRow row) {
        Meta = IsStarting ? LaunchStages.Label(row.LaunchStage) : MetaFor(row);
        CompactAge = IsStarting || row.Origin == AgentOrigin.Remote ? "" : CompactAgeFor(row);
        CompactSubtleMeta = SubtleMetaFor(row);
        var subagents = row.IsEndedSession ? 0 : SessionStatusDots.LiveSubagents(row.LiveSubagents, _work);
        var commands = row.IsEndedSession ? 0 : _work.Commands;
        RunningSubagentsTip = subagents > 0 ? SessionStatusDots.SubagentsRunning(subagents) : null;
        HasRunningSubagents = subagents > 0;
        RunningCommandsTip = commands > 0 ? SessionStatusDots.CommandsRunning(commands) : null;
        HasRunningCommands = commands > 0;
        this.RaisePropertyChanged(nameof(HasSimplifiedSubline));
        this.RaisePropertyChanged(nameof(ShowsInlinePullRequest));
    }

    string CompactAgeFor(AgentRow row) {
        var created = AsUtc(row.CreatedAt);
        var stamp = row is { IsEndedSession: true, EndedAt: { } endedRaw }
            ? (_sort == RailSort.Created ? created : AsUtc(row.LastActivityAt ?? endedRaw))
            : (_sort == RailSort.Created ? created : AsUtc(row.LastActivityAt ?? row.CreatedAt));
        var now = _time.GetUtcNow();
        var age = now - new DateTimeOffset(stamp);
        if (age < TimeSpan.FromMinutes(1)) return "now";
        if (age < TimeSpan.FromHours(1)) return $"{(int)age.TotalMinutes}m";
        if (age < TimeSpan.FromDays(1)) return $"{(int)age.TotalHours}h";
        if (age < TimeSpan.FromDays(14)) return $"{(int)age.TotalDays}d";
        if (age < TimeSpan.FromDays(60)) return $"{(int)(age.TotalDays / 7)}w";
        if (age < TimeSpan.FromDays(365)) return $"{Math.Max(2, (int)(age.TotalDays / 30))}mo";
        return $"{Math.Max(1, (int)(age.TotalDays / 365))}y";
    }

    string SubtleMetaFor(AgentRow row) {
        var repo = ShowsRepo ? RepoLabel : null;
        var machine = MachineBadge is { Length: > 0 } m ? $"on {m}" : null;
        var terminal = row.IsTerminalSession ? "terminal" : null;
        var attached = row.IsAttached ? AttachedLabel : null;
        if (row.IsEndedSession) return Join(repo, machine, terminal, attached);
        var kind = row.Kind is "agent" or "session" or AgentActionService.AttachedKind ? null : row.Kind;
        var borrowed = row.WorkLocation == WorkLocationText.Borrowed ? "borrowed" : null;
        return Join(repo, machine, terminal, attached, kind, borrowed);
    }

    /// Every row shows the time the rail sorts by, in one format: when the session started under
    /// Created, when it was last active otherwise. An ended row adds how long it ran; a live one its
    /// kind and borrow notes. A remote registry row's registration time is neither, so it shows no time.
    string MetaFor(AgentRow row) {
        var created = AsUtc(row.CreatedAt);
        if (row is { IsEndedSession: true, EndedAt: { } endedRaw }) {
            var ended = AsUtc(endedRaw);
            var shown = _sort == RailSort.Created ? created : AsUtc(row.LastActivityAt ?? endedRaw);
            return $"{Since(shown)} · {UptimeFormat.Format(ended - created)}";
        }
        var kind = row.Kind is "agent" or "session" or AgentActionService.AttachedKind ? null : row.Kind;
        var borrowed = row.WorkLocation == WorkLocationText.Borrowed ? "borrowed" : null;
        var age = row.Origin == AgentOrigin.Remote ? null
            : Since(_sort == RailSort.Created ? created : AsUtc(row.LastActivityAt ?? row.CreatedAt));
        return Join(kind, borrowed, age);
    }

    /// Exact to the minute under a day and to the hour under a week, so neighbouring rows a few
    /// hours apart never print the same label. No seconds: the rail refreshes once a minute.
    string Since(DateTime utc) {
        var now = _time.GetUtcNow();
        var at = new DateTimeOffset(utc);
        var age = now - at;
        if (age < TimeSpan.FromMinutes(1)) return "<1m ago";
        return age < TimeSpan.FromDays(7) ? $"{UptimeFormat.Format(age)} ago" : RelativeTime.Ago(at, now, _time.LocalTimeZone);
    }

    /// A local stamp is converted rather than relabelled: relabelling shifts it by the UTC offset,
    /// enough to move an age across a day boundary.
    static DateTime AsUtc(DateTime at) =>
        at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc);

    void RefreshAge() {
        var row = _row.Value;
        if (row.Origin is not (AgentOrigin.Local or AgentOrigin.Server)) return;
        RefreshMeta(row);
    }

    internal static string? Initials(string? name) {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Concat(words.Take(2).Select(word => char.ToUpperInvariant(word[0])));
    }

    static string Join(params string?[] parts) =>
        string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));

    public void Dispose() => _disposables.Dispose();
}
