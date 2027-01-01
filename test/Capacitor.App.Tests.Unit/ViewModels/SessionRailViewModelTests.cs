using System.Collections.Frozen;
using System.Globalization;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;
using DynamicData;
using TUnit.Assertions.Enums;

namespace Capacitor.App.Tests.Unit.ViewModels;

public class SessionRailViewModelTests {
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_initial_snapshot_qualifies_duplicate_repository_labels() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var directory = new FakeAgentDirectory();
        directory.Rows.AddOrUpdate([
            AgentRow.FromLocal(Dto("a", "/work/demo") with { Status = "Running" }, new RepoIdentity("path:/work/demo", "demo")),
            AgentRow.FromLocal(Dto("b", "/play/demo") with { Status = "Running" }, new RepoIdentity("path:/play/demo", "demo")),
        ]);

        using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
        await Assert.That(string.Join(", ", rail.Groups.Select(g => g.Label))).IsEqualTo("play/demo, work/demo");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Two_groups_with_the_same_name_show_their_parent_folders_until_one_goes() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
            rail.State = RailState.All;
            directory.Rows.AddOrUpdate(AgentRow.FromLocal(Dto("f", "/src/foo"), new RepoIdentity("path:/src/foo", "foo")));
            directory.Rows.AddOrUpdate(AgentRow.FromLocal(Dto("a", "/work/demo"), new RepoIdentity("path:/work/demo", "demo")));
            var play = AgentRow.FromLocal(Dto("b", "/play/demo"), new RepoIdentity("path:/play/demo", "demo"));
            directory.Rows.AddOrUpdate(play);

            await Assert.That(string.Join(", ", rail.Groups.Select(g => g.Label))).IsEqualTo("play/demo, work/demo, foo")
                .Because("groups that share a name stay side by side");

            directory.Rows.Remove(play);
            await Assert.That(string.Join(", ", rail.Groups.Select(g => g.Label))).IsEqualTo("demo, foo");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Attention_tracks_the_unfiltered_row_source_while_the_rail_hides_live_sessions() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
            rail.State = RailState.Ended;
            var waiting = AgentRow.FromLocal(Dto("waiting", "/repo") with { AwaitingInput = true }, new RepoIdentity("repo", "repo"));
            var failed = AgentRow.FromRemote(RemoteDto("failed", "owner", "repo") with { Status = "Failed" });
            var working = AgentRow.FromLocal(Dto("working", "/repo") with { AwaitingInput = false }, new RepoIdentity("repo", "repo"));
            directory.Rows.AddOrUpdate([waiting, failed, working]);

            await Assert.That(rail.Groups).IsEmpty();
            await Assert.That(rail.Attention).IsEqualTo((2, 1));
            rail.Scope = RailScope.Team;
            rail.Grouping = RailGrouping.Status;
            rail.State = RailState.Live;
            foreach (var group in rail.Groups) await group.ToggleCommand.Execute();
            await Assert.That(rail.Attention).IsEqualTo((2, 1));
            rail.State = RailState.Ended;

            directory.Rows.AddOrUpdate(waiting with { AwaitingInput = false });
            await Assert.That(rail.Attention).IsEqualTo((1, 1));
            directory.Rows.AddOrUpdate(failed with { Status = "Completed" });
            await Assert.That(rail.Attention).IsEqualTo((0, 0));
            directory.Rows.AddOrUpdate(working with { AwaitingInput = true });
            await Assert.That(rail.Attention).IsEqualTo((1, 0));
            directory.Rows.RemoveKey(working.Key);
            await Assert.That(rail.Attention).IsEqualTo((0, 0));
        });
    }

    static readonly RailProject Joined = new("a", "Alpha", ["ha"], "alpha");
    static readonly RailProject Unjoined = new("z", "Zeta", ["hz"], "zeta", Joined: false);

    [Test]
    public async Task Every_listed_project_maps_with_whether_the_viewer_is_in_it() {
        var mapped = ServerProjectsHttp.Map([
            new() { ProjectId = "1", Name = "Own", ViewerMembership = "owner", Slug = "own" },
            new() { ProjectId = "2", Name = "In", ViewerMembership = "member" },
            new() { ProjectId = "3", Name = "Out", ViewerMembership = "none", Slug = "out" }]);
        await Assert.That(mapped.Select(p => (p.Name, p.Joined, p.Slug))).IsEquivalentTo(
            new (string, bool, string?)[] { ("Own", true, "own"), ("In", true, null), ("Out", false, "out") }, CollectionOrdering.Matching);
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_project_menu_lists_joined_projects_first_and_searches_a_long_list() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            var projects = new BehaviorSubject<IReadOnlyList<RailProject>?>(null);
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System, projects: projects);
            await Assert.That(rail.ProjectMenuNote).IsNull();

            projects.OnNext([]);
            await Assert.That(rail.ProjectMenuNote).IsEqualTo("No projects on this server");

            projects.OnNext([Unjoined, Joined]);
            await Assert.That(rail.JoinedProjectOptions.Single().Project).IsEqualTo(Joined);
            await Assert.That(rail.OtherProjectOptions.Single().Project).IsEqualTo(Unjoined);
            await Assert.That(rail.OffersProjectSearch).IsFalse();
            await Assert.That(rail.ProjectMenuNote).IsNull();

            projects.OnNext([Unjoined, Joined, .. Enumerable.Range(0, 10).Select(i => new RailProject($"{i}", $"Beta {i}", [], Joined: false))]);
            await Assert.That(rail.OffersProjectSearch).IsTrue();
            rail.ProjectSearch = "zet";
            await Assert.That(rail.JoinedProjectOptions).IsEmpty();
            await Assert.That(rail.OtherProjectOptions.Single().Project).IsEqualTo(Unjoined);
            rail.ProjectSearch = "nothing";
            await Assert.That(rail.ProjectMenuNote).IsEqualTo("No projects match");
        });
    }

    /// Mine can leave the project empty, so it starts on everyone's; a choice made there is its own.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_project_the_viewer_has_not_joined_lists_everyones_sessions_and_keeps_the_scope_choice() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var sessions = new FakeServerSessionsService();
            RailPreferences? saved = null;
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System, sessions: sessions,
                persistPreferences: set => saved = set, projects: Observable.Return<IReadOnlyList<RailProject>?>([Joined, Unjoined]));

            rail.Project = Unjoined;
            await Assert.That(sessions.Scope).IsEqualTo(RailScope.Team);
            await Assert.That(rail.HasActiveFilters).IsFalse();
            await Assert.That(rail.CanResetFilters).IsFalse();
            await Assert.That(saved!.Scope).IsEqualTo(RailScope.Mine);
            await Assert.That(saved.Project).IsEqualTo(Unjoined);

            rail.SetScopeCommand.Execute(RailScope.Mine).Subscribe();
            await Assert.That(sessions.Scope).IsEqualTo(RailScope.Mine);
            await Assert.That(rail.HasActiveFilters).IsTrue();
            await Assert.That(saved.UnjoinedScope).IsEqualTo(RailScope.Mine);

            rail.ClearScopeFilterCommand.Execute().Subscribe();
            rail.Project = Joined;
            await Assert.That(sessions.Scope).IsEqualTo(RailScope.Mine);
            await Assert.That(rail.HasActiveFilters).IsFalse();
        });
    }

    /// The picked project's name must not stand over the previous one's sessions without saying they are being replaced.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Picking_a_project_or_scope_reads_as_switching_until_its_sessions_land() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var sessions = new FakeServerSessionsService();
            var projects = new BehaviorSubject<IReadOnlyList<RailProject>?>([Joined, Unjoined]);
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System, sessions: sessions, projects: projects);
            await Assert.That(rail.IsSwitching).IsFalse();

            rail.Project = Joined;
            await Assert.That(rail.IsSwitching).IsTrue();
            sessions.Settle();
            await Assert.That(rail.IsSwitching).IsFalse();

            rail.Scope = RailScope.Team;
            await Assert.That(rail.IsSwitching).IsTrue();
            sessions.Settle();
            await Assert.That(rail.IsSwitching).IsFalse();

            projects.OnNext([Joined with { Name = "Renamed" }, Unjoined]);
            await Assert.That(rail.ProjectLabel).IsEqualTo("Renamed");
            await Assert.That(rail.IsSwitching).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_unjoined_project_survives_a_restart_and_links_to_the_web_when_empty() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            string? opened = null;
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System,
                preferences: RailPreferences.Default with { Project = Unjoined },
                projects: Observable.Return<IReadOnlyList<RailProject>?>([Joined, Unjoined]), openProjectOnWeb: slug => opened = slug);
            await Assert.That(rail.Project).IsEqualTo(Unjoined);
            await Assert.That(rail.EmptyText).StartsWith("Nothing in Zeta is visible to you");
            await Assert.That(rail.OffersProjectOnWeb).IsTrue();
            rail.OpenProjectOnWebCommand!.Execute().Subscribe();
            await Assert.That(opened).IsEqualTo("zeta");

            rail.Project = Joined;
            await Assert.That(rail.OffersProjectOnWeb).IsFalse();
            await Assert.That(rail.EmptyText).IsEqualTo("No sessions");
        });
    }

    /// A teammate's work item is listed in a project the viewer has not joined under Team scope, and hidden under Mine.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(true, 0)]
    [Arguments(false, 1)]
    public async Task Others_work_items_are_listed_only_in_an_unjoined_project(bool joined, int listed) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System,
                preferences: RailPreferences.Default with { Project = joined ? Joined : Unjoined },
                readWorkItems: (_, _) => Task.FromResult<RailWorkItems?>(new(true,
                    [new("w", "Theirs", 0, 0, new Dictionary<string, string>(), [], CreatedBy: "them")])));
            await Assert.That(rail.WorkItemGroups.Count).IsEqualTo(listed);
        });
    }

    /// Switching an unjoined project to Mine hides teammates' sessions under work items and restores them on Team.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Mine_scope_in_an_unjoined_project_hides_teammates_work_item_sessions() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var sessions = new FakeServerSessionsService();
            sessions.ViewerIdsSubject.OnNext(new HashSet<string> { "me" });
            var theirs = AgentRow.FromLocal(Dto("s1", "/z") with { SessionId = "s1" }, new RepoIdentity("repo:acme/z", "z")) with { RepoHash = "hz" };
            directory.Rows.AddOrUpdate(theirs);
            var wi = new RailWorkItem("w", "Theirs", 0, 0,
                new Dictionary<string, string> { ["s1"] = RailWorkItem.NoPart },
                [new WorkItemSessionDto { SessionId = "s1", Owner = new RepoSessionOwnerDto { UserId = "them" }, LastActivityAt = DateTimeOffset.UtcNow }],
                CreatedBy: "them");
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System, sessions: sessions,
                preferences: RailPreferences.Default with { Project = Unjoined },
                projects: Observable.Return<IReadOnlyList<RailProject>?>([Joined, Unjoined]),
                readWorkItems: (_, _) => Task.FromResult<RailWorkItems?>(new(true, [wi])));

            await Assert.That(rail.Scope).IsEqualTo(RailScope.Team);
            await Assert.That(rail.WorkItemGroups.Count).IsEqualTo(1);
            await Assert.That(rail.WorkItemGroups[0].Sessions.Count).IsEqualTo(1);

            rail.Scope = RailScope.Mine;
            sessions.Settle();
            await Assert.That(rail.WorkItemGroups).IsEmpty();

            rail.Scope = RailScope.Team;
            sessions.Settle();
            await Assert.That(rail.WorkItemGroups.Count).IsEqualTo(1);
            await Assert.That(rail.WorkItemGroups[0].Sessions.Count).IsEqualTo(1);
        });
    }

    /// A headerless group has no disclosure header, so a stale collapsed entry cannot hide its sessions.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Headerless_group_stays_expanded_even_when_preferences_mark_it_collapsed() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate(AgentRow.FromLocal(Dto("a1", "/repo"), new RepoIdentity("repo:acme/repo", "repo")));
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System,
                preferences: RailPreferences.Default with { Grouping = RailGrouping.None, Collapsed = ["all"] });

            await Assert.That(rail.SessionGroups.Single().IsExpanded).IsTrue();
            await Assert.That(rail.CanFoldSessions).IsFalse();
        });
    }

    /// A local Failed agent has exited and must not count as live on a collapsed group header.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Collapsed_group_excludes_failed_local_agents_from_live_count() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate([
                AgentRow.FromLocal(Dto("f1", "/repo") with { Status = "Failed" }, new RepoIdentity("repo:acme/repo", "repo")),
                AgentRow.FromLocal(Dto("r1", "/repo") with { Status = "Running" }, new RepoIdentity("repo:acme/repo", "repo")),
            ]);
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System,
                preferences: RailPreferences.Default with { Collapsed = ["repo:acme/repo"] });

            await Assert.That(rail.SessionGroups.Single().LiveText).IsEqualTo("1 live");
        });
    }

    /// A working session in a project the rail is not showing marks that project and the picker; a selected
    /// project's own work, or an idle session elsewhere, marks neither.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Picker_marks_a_project_with_a_working_session_the_rail_is_not_showing() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            RailProject a = new("a", "A", ["ha"]), b = new("b", "B", ["hb"]);
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System,
                preferences: RailPreferences.Default with { Project = a },
                projects: Observable.Return<IReadOnlyList<RailProject>>([a, b]));
            var inB = AgentRow.FromLocal(Dto("b1", "/b") with { AwaitingInput = true }, new RepoIdentity("b", "b")) with { RepoHash = "hb" };
            directory.Rows.AddOrUpdate(inB);
            await Assert.That(rail.HasRunningElsewhere).IsFalse();

            directory.Rows.AddOrUpdate(inB with { AwaitingInput = false });
            await Assert.That(rail.ProjectOptions.Select(o => o.HasRunning)).IsEquivalentTo(new[] { false, true }, CollectionOrdering.Matching);
            await Assert.That(rail.HasRunningElsewhere).IsTrue();

            rail.Project = b;
            await Assert.That(rail.HasRunningElsewhere).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Permission_and_answer_changes_count_each_present_row_once() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var pending = new BehaviorSubject<IReadOnlySet<string>>(FrozenSet<string>.Empty);
            using var answers = new BehaviorSubject<IReadOnlySet<string>>(FrozenSet<string>.Empty);
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System,
                agentsWithPending: pending, agentsAwaitingAnswer: answers);
            var row = AgentRow.FromLocal(Dto("a", "/repo") with { AwaitingInput = false }, new RepoIdentity("repo", "repo"));
            directory.Rows.AddOrUpdate(row);
            await Assert.That(rail.Attention.Count).IsEqualTo(0);

            pending.OnNext(new HashSet<string> { "a", "absent" });
            await Assert.That(rail.Attention.Count).IsEqualTo(1);
            answers.OnNext(new HashSet<string> { "a" });
            await Assert.That(rail.Attention.Count).IsEqualTo(1);
            pending.OnNext(FrozenSet<string>.Empty);
            await Assert.That(rail.Attention.Count).IsEqualTo(1);
            answers.OnNext(FrozenSet<string>.Empty);
            await Assert.That(rail.Attention.Count).IsEqualTo(0);
            pending.OnNext(new HashSet<string> { "a" });
            directory.Rows.RemoveKey(row.Key);
            await Assert.That(rail.Attention.Count).IsEqualTo(0);
        });
    }

    // "/x/wt/<leaf>" resolves to "/x" — a stand-in for GitRepository.ResolveMainRepoRoot so no
    // test touches real .git files.
    static string Resolve(string path) {
        var marker = path.IndexOf("/wt/", StringComparison.Ordinal);
        return marker < 0 ? path : path[..marker];
    }

    static AgentStatusDto Dto(string id, string? repoPath, string status = "Running", DateTime? created = null) =>
        new(id, "agent", "claude", repoPath, status, null, null, null, created ?? DateTime.UtcNow, null, null);

    static AgentInstanceDto RemoteDto(string id, string owner, string repo, string daemon = "work-mac") => new() {
        AgentId = id, Status = "Running", DaemonName = daemon, OwnerUserId = "u1", Vendor = "claude",
        RepoOwner = owner, RepoName = repo,
    };

    /// Builds the rail over a fresh AgentDirectory — daemon and remote fed by the fakes, repo
    /// identity resolved by originUrl (null unless a test needs merged remote/local groups).
    static (FakeDaemonClientService Service, FakeRemoteAgents Remote, SessionRailViewModel Rail) Build(
            Action<string>? open = null, Action<string>? openRemote = null,
            Func<string, string>? resolveRepoRoot = null, Func<string, string?>? originUrl = null) {
        var service = new FakeDaemonClientService();
        var remote = new FakeRemoteAgents();
        var directory = new AgentDirectory(
            service, remote, new FakeServerLane(), new RepoIdentityResolver(originUrl ?? (_ => null)),
            resolveRepoRoot ?? Resolve, null, null, TimeProvider.System);
        var rail = new SessionRailViewModel(
            directory, open ?? (_ => { }), openRemote ?? (_ => { }), TimeProvider.System, afterPaint: run => run());
        return (service, remote, rail);
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Row_revisions_preserve_commands_and_bindings_and_refresh_all_session_facts() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            var opened = new List<string>();
            using var prs = new BehaviorSubject<IReadOnlyDictionary<string, RailPullRequestSummary>>(
                new Dictionary<string, RailPullRequestSummary> {
                    ["published"] = new([new(Cli.Core.PullRequests.PullRequestWire.Subject(FakePullRequestSource.Link(42)), null, "Open")])
                });
            using var rail = new SessionRailViewModel(directory, opened.Add, _ => { }, TimeProvider.System, pullRequests: prs, afterPaint: run => run());
            var row = AgentRow.FromLocal(Dto("a", "/repo") with { SessionId = null }, new RepoIdentity("path:/repo", "repo"));
            directory.Rows.AddOrUpdate(row);
            var session = rail.Groups.Single().Sessions.Single();
            var command = session.OpenCommand;
            rail.OpenSessionKey = "local:a";
            directory.Rows.AddOrUpdate(row with { Title = "Updated", Model = "new model", SessionId = "published", LiveSubagents = 2, AwaitingInput = false });
            await Assert.That(ReferenceEquals(session, rail.Groups.Single().Sessions.Single())).IsTrue();
            await Assert.That(ReferenceEquals(command, session.OpenCommand)).IsTrue();
            await Assert.That(session.Primary).IsEqualTo("Updated");
            await Assert.That(session.Model).IsEqualTo("new model");
            await Assert.That(session.Tooltip).Contains("2 subagents running");
            await Assert.That(session.Status.Kind).IsEqualTo(AgentStatusKind.Working);
            await Assert.That(session.IsSelected).IsTrue();
            await Assert.That(session.PullRequest!.Subject!.Number).IsEqualTo(42);
            await session.OpenCommand.Execute();
            await Assert.That(opened).IsEquivalentTo(["a"]);
            directory.Rows.RemoveKey(row.Key);
            prs.OnNext(new Dictionary<string, RailPullRequestSummary>());
            await Assert.That(session.PullRequest!.Subject!.Number).IsEqualTo(42);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_selected_pending_launch_stays_selected_when_published_without_selecting_its_remote_namesake() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            var identity = new RepoIdentity("path:/repo", "repo");
            var pending = AgentRow.FromPending(new PendingLaunchDto("same", "claude", "/repo", "Launching", DateTime.UtcNow, "spawned"), identity);
            directory.Rows.AddOrUpdate(pending);
            directory.Rows.AddOrUpdate(AgentRow.FromRemote(RemoteDto("same", "owner", "repo")));
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);

            rail.OpenSessionKey = "local:same";
            await Assert.That(rail.Groups.SelectMany(repo => repo.Sessions).Single(row => row.IsSelected).Key).IsEqualTo("pending:same");

            directory.Rows.Edit(rows => {
                rows.RemoveKey(pending.Key);
                rows.AddOrUpdate(AgentRow.FromLocal(Dto("same", "/repo"), identity));
            });
            await Assert.That(rail.Groups.SelectMany(repo => repo.Sessions).Single(row => row.IsSelected).Key).IsEqualTo("local:same");

            rail.OpenSessionKey = "remote:same";
            await Assert.That(rail.Groups.SelectMany(repo => repo.Sessions).Single(row => row.IsSelected).Key).IsEqualTo("remote:same");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Unrelated_pending_changes_leave_other_session_presentations_untouched() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var pending = new BehaviorSubject<IReadOnlySet<string>>(new HashSet<string>());
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System, pending);
            directory.Rows.AddOrUpdate(AgentRow.FromLocal(Dto("a", "/a"), new RepoIdentity("path:/a", "a")));
            directory.Rows.AddOrUpdate(AgentRow.FromLocal(Dto("b", "/b"), new RepoIdentity("path:/b", "b")));
            foreach (var repo in rail.Groups) await repo.ToggleCommand.Execute();
            var unaffected = rail.Groups.Single(repo => repo.Label == "b");
            var status = unaffected.Sessions.Single().Status;
            pending.OnNext(new HashSet<string> { "a" });
            await Assert.That(ReferenceEquals(status, unaffected.Sessions.Single().Status)).IsTrue();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Session_age_advances_without_directory_revisions() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
            using var directory = new FakeAgentDirectory();
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, time);
            directory.Rows.AddOrUpdate(AgentRow.FromLocal(Dto("a", "/repo", created: time.GetUtcNow().UtcDateTime), new RepoIdentity("path:/repo", "repo")));
            var session = rail.Groups.Single().Sessions.Single();
            await Assert.That(session.Age).IsEqualTo("now");
            time.Advance(TimeSpan.FromMinutes(2));
            await Assert.That(session.Age).IsEqualTo("2m");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Revealing_a_session_honors_origin_and_covers_pending_sessions() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate(AgentRow.FromLocal(Dto("same", "/local"), new RepoIdentity("path:/local", "local")));
            directory.Rows.AddOrUpdate(AgentRow.FromRemote(RemoteDto("same", "owner", "remote")));
            directory.Rows.AddOrUpdate(AgentRow.FromPending(new PendingLaunchDto("pending", "claude", "/pending", "Title", DateTime.UtcNow, "spawned"),
                new RepoIdentity("path:/pending", "pending")));
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
            foreach (var repo in rail.Groups) repo.ToggleCommand.Execute().Subscribe();
            rail.NotifySessionOpened("same", AgentOrigin.Remote);
            await Assert.That(rail.Groups.Single(r => r.IsExpanded).Label).IsEqualTo("owner/remote");
            rail.Groups.Single(r => r.IsExpanded).ToggleCommand.Execute().Subscribe();
            rail.NotifySessionOpened("same", AgentOrigin.Local);
            await Assert.That(rail.Groups.Single(r => r.IsExpanded).Label).IsEqualTo("local");
            rail.Groups.Single(r => r.IsExpanded).ToggleCommand.Execute().Subscribe();
            rail.NotifySessionOpened("pending", AgentOrigin.Local);
            await Assert.That(rail.Groups.Single(r => r.IsExpanded).Label).IsEqualTo("pending");
            rail.Groups.Single(r => r.IsExpanded).ToggleCommand.Execute().Subscribe();
            rail.NotifySessionOpened("missing", AgentOrigin.Local);
            await Assert.That(rail.Groups.Any(r => r.IsExpanded)).IsFalse();
        });
    }

    /// Stepping follows the drawn order across groups, skips a folded group's rows, starts from an
    /// end when nothing is selected and stops at either end.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Stepping_opens_the_adjacent_shown_session_in_rail_order() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            var opened = new List<string>();
            using var rail = new SessionRailViewModel(directory, opened.Add, _ => { }, TimeProvider.System, afterPaint: run => run());
            var now = DateTime.UtcNow;
            void Add(string id, string repo, int minutesAgo) =>
                directory.Rows.AddOrUpdate(AgentRow.FromLocal(Dto(id, $"/{repo}", created: now.AddMinutes(-minutesAgo)), new RepoIdentity($"path:/{repo}", repo)));
            Add("a-new", "a", 1);
            Add("a-old", "a", 5);
            Add("b-only", "b", 2);
            Add("c-only", "c", 3);
            await rail.Groups.Single(g => g.Label == "b").ToggleCommand.Execute();

            await Assert.That(rail.OpenAdjacent(1)).IsTrue();
            await Assert.That(rail.OpenAdjacent(-1)).IsTrue();
            await Assert.That(opened).IsEquivalentTo(["a-new", "c-only"], CollectionOrdering.Matching);

            opened.Clear();
            rail.OpenSessionKey = "local:a-old";
            await rail.OpenNextSessionCommand.Execute();
            rail.OpenSessionKey = "local:c-only";
            await rail.OpenPreviousSessionCommand.Execute();
            await Assert.That(opened).IsEquivalentTo(["c-only", "a-old"], CollectionOrdering.Matching);

            opened.Clear();
            await Assert.That(rail.OpenAdjacent(1)).IsFalse();
            rail.OpenSessionKey = "local:b-only";
            await Assert.That(rail.OpenAdjacent(-1)).IsTrue();
            rail.OpenSessionKey = "local:a-new";
            await Assert.That(rail.OpenAdjacent(-1)).IsFalse();
            await Assert.That(opened).IsEquivalentTo(["a-old"], CollectionOrdering.Matching);
        });
    }

    /// The default order is newest first, ties by id; a status flip never moves a row, a changed
    /// time does, and the same rows arriving in another order land in the same places.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Newest_first_order_survives_updates_and_reversed_refreshes() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (service, _, rail) = Build();
            using (rail) {
                var created = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
                var rows = new[] { Dto("c", "/repo", created: created.AddHours(1)),
                    Dto("b", "/repo", created: created), Dto("a", "/repo", created: created) };
                service.Agents.AddOrUpdate(rows);
                await Assert.That(rail.Groups.Single().Sessions.Select(s => s.Id))
                    .IsEquivalentTo(["c", "a", "b"], CollectionOrdering.Matching);
                service.Agents.AddOrUpdate(rows[1] with { Title = "Updated title", AwaitingInput = true });
                await Assert.That(rail.Groups.Single().Sessions.Select(s => s.Id))
                    .IsEquivalentTo(["c", "a", "b"], CollectionOrdering.Matching);
                var session = rail.Groups.Single().Sessions.Single(row => row.Id == "b");
                service.Agents.AddOrUpdate(rows[1] with { CreatedAt = created.AddHours(2) });
                await Assert.That(rail.Groups.Single().Sessions.Select(row => row.Id))
                    .IsEquivalentTo(["b", "c", "a"], CollectionOrdering.Matching);
                await Assert.That(ReferenceEquals(session, rail.Groups.Single().Sessions.First())).IsTrue();
                service.Agents.Clear();
                service.Agents.AddOrUpdate(rows.Reverse());
                await Assert.That(rail.Groups.Single().Sessions.Select(s => s.Id))
                    .IsEquivalentTo(["c", "a", "b"], CollectionOrdering.Matching);
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Groups_sessions_under_repository_with_no_repository_last() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (service, _, rail) = Build();
            using (rail) {
                service.Agents.AddOrUpdate(Dto("a1", "/dev/zeta"));
                service.Agents.AddOrUpdate(Dto("a2", "/dev/alpha/wt/feature-x"));
                service.Agents.AddOrUpdate(Dto("a3", "/dev/alpha"));
                service.Agents.AddOrUpdate(Dto("a4", null));

                await Assert.That(rail.Groups.Select(r => r.Label))
                    .IsEquivalentTo(["alpha", "zeta", "No repository"], CollectionOrdering.Matching);

                var alpha = rail.Groups[0];
                await Assert.That(alpha.Sessions.Select(row => row.Id)).IsEquivalentTo(["a2", "a3"]);

                var noRepo = rail.Groups[2];
                await Assert.That(noRepo.IsNoRepository).IsTrue();
                await Assert.That(noRepo.Sessions.Select(row => row.Id)).IsEquivalentTo(["a4"]);
            }
        });
    }

    /// `/repo` and `/repo/` are one repository — without separator normalization the rail would
    /// show two same-leaf groups for one checkout.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Trailing_separators_do_not_split_a_repository_group() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (service, _, rail) = Build();
            using (rail) {
                service.Agents.AddOrUpdate(Dto("a1", "/dev/alpha"));
                service.Agents.AddOrUpdate(Dto("a2", "/dev/alpha/"));

                await Assert.That(rail.Groups).Count().IsEqualTo(1);
                await Assert.That(rail.Groups[0].Key).IsEqualTo("path:/dev/alpha");
                await Assert.That(rail.Groups[0].RootDisplay).IsEqualTo("/dev/alpha");
                await Assert.That(rail.Groups[0].Sessions.Select(s => s.Id))
                    .IsEquivalentTo(["a1", "a2"]);
            }
        });
    }

    /// A reviewer that borrowed a checkout belongs on that checkout's node, beside the session it
    /// reviews, including a snapshot reviewer that names its borrowed checkout.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_borrowed_reviewer_files_under_the_worktree_it_reviews() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (service, _, rail) = Build();
            using (rail) {
                const string worktree = "/dev/alpha/wt/agent-1";
                service.Agents.AddOrUpdate(Dto("p1", "/dev/alpha") with { WorktreePath = worktree, WorkLocation = "owned" });
                service.Agents.AddOrUpdate(Dto("r1", "/dev/alpha") with {
                    WorktreePath = worktree, WorkLocation = "borrowed", BorrowedFrom = worktree });
                service.Agents.AddOrUpdate(Dto("s1", "/dev/alpha") with {
                    WorktreePath = "/snapshots/borrowed-1", WorkLocation = "borrowed", BorrowedFrom = worktree });

                var node = rail.Groups.Single();
                await Assert.That(node.Sessions.Select(s => s.Id)).IsEquivalentTo(["p1", "r1", "s1"]);

                await Assert.That(node.Sessions.Single(row => row.Id == "s1").CheckoutPath).IsEqualTo(worktree);
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Groups_track_the_cache() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (service, _, rail) = Build();
            using (rail) {
                await Assert.That(rail.IsEmpty).IsTrue();
                service.Agents.AddOrUpdate(Dto("a1", "/dev/alpha"));
                service.Agents.AddOrUpdate(Dto("a2", "/dev/alpha/wt/feature-x"));
                await Assert.That(rail.IsEmpty).IsFalse();
                await Assert.That(rail.Groups[0].Sessions.Count).IsEqualTo(2);

                service.Agents.RemoveKey("a2");
                await Assert.That(rail.Groups[0].Sessions.Count).IsEqualTo(1);
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Selecting_a_session_does_not_reorder_the_directory_rows() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (service, _, rail) = Build();
            using (rail) {
                var old = Dto("a1", "/dev/alpha", created: DateTime.UtcNow.AddHours(-2));
                service.Agents.AddOrUpdate(old);
                service.Agents.AddOrUpdate(Dto("a2", "/dev/alpha", created: DateTime.UtcNow.AddHours(-1)));
                await Assert.That(rail.Groups[0].Sessions[0].Id).IsEqualTo("a2");
                await Assert.That(rail.Groups[0].Sessions[1].Id).IsEqualTo("a1");
                rail.OpenSessionKey = "local:a1";
                await Assert.That(rail.Groups[0].Sessions[1].Id).IsEqualTo("a1");
                await Assert.That(rail.Groups[0].Sessions[1].IsSelected).IsTrue();
                await Assert.That(rail.Groups[0].Sessions[0].Id).IsEqualTo("a2");
                await Assert.That(rail.Groups[0].Sessions[1].Id).IsEqualTo("a1");
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Repository_collapse_survives_updates_and_group_recreation() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (service, _, rail) = Build();
            using (rail) {
                service.Agents.AddOrUpdate(Dto("a1", "/dev/alpha"));
                service.Agents.AddOrUpdate(Dto("b1", "/dev/beta"));
                var alpha = rail.Groups.Single(g => g.Label == "alpha");
                await Assert.That(alpha.IsExpanded).IsTrue();
                alpha.ToggleCommand.Execute().Subscribe();
                service.Agents.AddOrUpdate(Dto("a2", "/dev/alpha"));
                rail.OpenSessionKey = "local:a2";
                await Assert.That(alpha.IsExpanded).IsFalse();
                await Assert.That(alpha.Sessions.Count).IsEqualTo(2);
                await Assert.That(rail.Groups.Single(g => g.Label == "beta").IsExpanded).IsTrue();
                service.Agents.RemoveKeys(["a1", "a2"]);
                service.Agents.AddOrUpdate(Dto("a3", "/dev/alpha"));
                var recreated = rail.Groups.Single(g => g.Label == "alpha");
                await Assert.That(recreated.IsExpanded).IsFalse();
                recreated.ToggleCommand.Execute().Subscribe();
                service.Agents.RemoveKey("a3");
                service.Agents.AddOrUpdate(Dto("a4", "/dev/alpha"));
                await Assert.That(rail.Groups.Single(g => g.Label == "alpha").IsExpanded).IsTrue();
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Dispose_stops_tracking() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (service, _, rail) = Build();
            service.Agents.AddOrUpdate(Dto("a1", "/dev/alpha"));
            rail.Dispose();
            service.Agents.AddOrUpdate(Dto("a2", "/dev/zeta"));
            await Assert.That(rail.Groups).Count().IsEqualTo(1);
        });
    }

    /// The window's close and the app's quit both clear the selection after the app has disposed
    /// the rail; that must not throw.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Selection_changes_after_dispose_are_ignored() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, _, rail) = BuildWithControls();
            using (directory) using (sessions) {
                rail.OpenSessionKey = "server:s1";
                rail.Dispose();
                rail.OpenSessionKey = null;
                rail.OpenSessionKey = "local:a1";
                await Assert.That(sessions.Kept).IsEqualTo("s1");
            }
        });
    }

    /// A quit can still drive the rail's controls after the app has disposed it; that must not
    /// throw, reach the service or persist.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Control_changes_after_dispose_are_ignored() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, persisted, rail) = BuildWithControls();
            using (directory) using (sessions) {
                rail.Dispose();
                rail.SetScopeCommand.Execute(RailScope.Team).Subscribe();
                rail.Scope = RailScope.Team;
                rail.State = RailState.Ended;
                rail.Grouping = RailGrouping.Date;
                rail.Sort = RailSort.Title;
                rail.Descending = !rail.Descending;
                rail.ApplyPreferences(new RailPreferences(RailScope.Team, RailState.Ended, RailGrouping.Date, RailSort.Title, false, []));

                await Assert.That(sessions.Scope).IsEqualTo(RailScope.Mine);
                await Assert.That(persisted).IsEmpty();
            }
        });
    }

    /// A local checkout and a remote agent on the same GitHub repo land in one repo group — the
    /// remote session carries the machine badge, the local one doesn't.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task RemoteRowsGroupWithLocalRowsOfTheSameRepository() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (service, remote, rail) = Build(originUrl: _ => "git@github.com:kurrent-io/kcap-cli.git");
            using (rail) {
                service.Agents.AddOrUpdate(Dto("a1", "/dev/alpha"));
                remote.Cache.AddOrUpdate(RemoteDto("b1", "kurrent-io", "kcap-cli"));

                await Assert.That(rail.Groups).Count().IsEqualTo(1);
                await Assert.That(rail.Groups.Single().RootDisplay).IsEqualTo("kurrent-io/kcap-cli");
                var sessions = rail.Groups.Single().Sessions.ToList();
                await Assert.That(sessions).Count().IsEqualTo(2);

                var local = sessions.Single(s => s.Id == "a1");
                var remoteSession = sessions.Single(s => s.Id == "b1");
                await Assert.That(local.MachineBadge).IsNull();
                await Assert.That(remoteSession.MachineBadge).IsEqualTo("work-mac");
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_clicked_row_is_selected_before_its_open_runs_and_a_refused_open_reverts_it() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var paints = new Queue<Action>();
            var opened = new List<string>();
            var (directory, rail) = OpeningRail(paints, opened, refuse: "refused");
            using (directory)
            using (rail) {
                RailSessionViewModel Row(string id) => rail.Groups.Single().Sessions.Single(s => s.Id == id);

                Row("next").OpenCommand.Execute().Subscribe();
                await Assert.That(Row("next").IsSelected).IsTrue();
                await Assert.That(Row("open").IsSelected).IsFalse();
                await Assert.That(opened).IsEmpty();
                paints.Dequeue()();
                await Assert.That(opened).IsEquivalentTo(["next"]);
                await Assert.That(Row("next").IsSelected).IsTrue();

                Row("refused").OpenCommand.Execute().Subscribe();
                await Assert.That(Row("refused").IsSelected).IsTrue();
                paints.Dequeue()();
                await Assert.That(Row("refused").IsSelected).IsFalse();
                await Assert.That(Row("next").IsSelected).IsTrue();
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Only_an_open_that_goes_through_clears_the_unread_marker() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var paints = new Queue<Action>();
            var (directory, rail) = OpeningRail(paints, [], refuse: "refused");
            using (directory)
            using (rail) {
                RailSessionViewModel Row(string id) => rail.Groups.Single().Sessions.Single(s => s.Id == id);
                foreach (var id in new[] { "next", "refused" })
                    foreach (var awaiting in new[] { false, true })
                        directory.Rows.AddOrUpdate(AgentRow.FromLocal(Dto(id, "/repo") with { AwaitingInput = awaiting }, new RepoIdentity("path:/repo", "repo")));
                await Assert.That(Row("refused").IsUnread).IsTrue();
                await Assert.That(Row("next").IsUnread).IsTrue();

                Row("refused").OpenCommand.Execute().Subscribe();
                paints.Dequeue()();
                await Assert.That(Row("refused").IsUnread).IsTrue();

                Row("next").OpenCommand.Execute().Subscribe();
                paints.Dequeue()();
                await Assert.That(Row("next").IsUnread).IsFalse();
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Signing_out_empties_the_project_list_and_keeps_the_remembered_project() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var project = new RailProject("a", "Alpha", []);
            var projects = new BehaviorSubject<IReadOnlyList<RailProject>?>([project]);
            using var directory = new FakeAgentDirectory();
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System, projects: projects);
            rail.Project = project;
            await Assert.That(rail.ProjectOptions).Count().IsEqualTo(1);

            projects.OnNext(null);
            await Assert.That(rail.ProjectOptions).IsEmpty();
            await Assert.That(rail.Project).IsEqualTo(project);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Opening_a_work_item_supersedes_a_session_open_not_yet_run() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var paints = new Queue<Action>();
            var opened = new List<string>();
            var (directory, rail) = OpeningRail(paints, opened, refuse: null);
            using (directory)
            using (rail) {
                rail.Groups.Single().Sessions.Single(s => s.Id == "next").OpenCommand.Execute().Subscribe();
                rail.OpenWorkItemId = "WI-1";
                paints.Dequeue()();

                await Assert.That(opened).IsEmpty();
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_later_click_supersedes_an_open_not_yet_run() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var paints = new Queue<Action>();
            var opened = new List<string>();
            var (directory, rail) = OpeningRail(paints, opened, refuse: null);
            using (directory)
            using (rail) {
                RailSessionViewModel Row(string id) => rail.Groups.Single().Sessions.Single(s => s.Id == id);

                Row("next").OpenCommand.Execute().Subscribe();
                Row("refused").OpenCommand.Execute().Subscribe();
                while (paints.Count > 0) paints.Dequeue()();

                await Assert.That(opened).IsEquivalentTo(["refused"]);
                await Assert.That(Row("refused").IsSelected).IsTrue();
                await Assert.That(Row("next").IsSelected).IsFalse();
            }
        });
    }

    static (FakeAgentDirectory Directory, SessionRailViewModel Rail) OpeningRail(Queue<Action> paints, List<string> opened, string? refuse) {
        var directory = new FakeAgentDirectory();
        SessionRailViewModel? rail = null;
        rail = new SessionRailViewModel(directory, id => {
            opened.Add(id);
            if (id != refuse) rail!.OpenSessionKey = $"local:{id}";
        }, _ => { }, TimeProvider.System, afterPaint: paints.Enqueue);
        foreach (var id in new[] { "open", "next", "refused" })
            directory.Rows.AddOrUpdate(AgentRow.FromLocal(Dto(id, "/repo"), new RepoIdentity("path:/repo", "repo")));
        rail.OpenSessionKey = "local:open";
        return (directory, rail);
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task RemoteRowOpensInWebNotInWorkspace() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            string? openedLocal = null;
            string? openedRemote = null;
            var (_, remote, rail) = Build(open: id => openedLocal = id, openRemote: id => openedRemote = id);
            using (rail) {
                remote.Cache.AddOrUpdate(RemoteDto("b1", "o", "r"));

                var session = rail.Groups.Single().Sessions.Single();
                session.OpenCommand.Execute().Subscribe();

                await Assert.That(openedRemote).IsEqualTo("b1");
                await Assert.That(openedLocal).IsNull();
            }
        });
    }

    /// A remote agent with no resolved GitHub identity falls to the "daemon:" group key — its
    /// RootDisplay names the checkout and the daemon, never the raw key.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task RootDisplay_names_a_daemon_scoped_repo_by_path_and_daemon() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (service, remote, rail) = Build();
            using (rail) {
                service.Agents.AddOrUpdate(Dto("a1", "/dev/alpha"));
                remote.Cache.AddOrUpdate(new AgentInstanceDto {
                    AgentId = "b1", Status = "Running", DaemonName = "work-mac", OwnerUserId = "u1",
                    Vendor = "claude", RepoPath = "/srv/beta",
                });

                var alpha = rail.Groups.Single(r => r.Label == "alpha");
                await Assert.That(alpha.RootDisplay).IsEqualTo("/dev/alpha");

                var beta = rail.Groups.Single(r => r.Label == "beta");
                await Assert.That(beta.RootDisplay).IsEqualTo("/srv/beta on work-mac");
            }
        });
    }

    /// A group named by its folder says so; one named by a repository's remote does not.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_folder_group_reads_as_a_folder_and_a_remote_repository_does_not() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (service, remote, rail) = Build();
            using (rail) {
                service.Agents.AddOrUpdate(Dto("a1", "/dev/scratch"));
                remote.Cache.AddOrUpdate(RemoteDto("b1", "kurrent-io", "kcap-cli"));

                var folder = rail.Groups.Single(r => r.Label == "scratch");
                await Assert.That(folder.IsFolder).IsTrue();
                await Assert.That(folder.Tooltip).StartsWith("/dev/scratch\nFolder, not a repository with a remote");
                await Assert.That(folder.ToggleAccessibleName).Contains(" folder scratch");

                var repository = rail.Groups.Single(r => r.Label == "kurrent-io/kcap-cli");
                await Assert.That(repository.IsFolder).IsFalse();
                await Assert.That(repository.ToggleAccessibleName).DoesNotContain("folder");
            }
        });
    }

    // ── controls, grouping, sorting, paging ────────────────────────────────────────────────────

    static readonly DateTime Noon = new(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc);

    static AgentRow Server(string id, string status = "ended", DateTime? lastActivity = null, string? title = null, string? repoName = "kcap-cli") =>
        AgentRow.FromServer(new RepoSessionDto {
            SessionId = id, Status = status, Vendor = "claude", Title = title ?? id,
            Owner = new() { UserId = "me", DisplayName = "Alexey" },
            StartedAt = new DateTimeOffset((lastActivity ?? Noon).AddHours(-1)),
            LastActivityAt = new DateTimeOffset(lastActivity ?? Noon),
            EndedAt = status == "ended" ? new DateTimeOffset(lastActivity ?? Noon) : null,
            Repo = repoName is null ? null : new() { Hash = "h", Owner = "kurrent-io", Name = repoName },
        }, hostedPresentation: false);

    static AgentRow Local(string id, string status = "Running", DateTime? created = null, string? title = null, bool? awaiting = null) =>
        AgentRow.FromLocal(Dto(id, "/repo", status, created ?? Noon) with { Title = title ?? id, AwaitingInput = awaiting }, new RepoIdentity("repo:kurrent-io/kcap-cli", "kurrent-io/kcap-cli"));

    static (FakeAgentDirectory Directory, FakeServerSessionsService Sessions, Microsoft.Extensions.Time.Testing.FakeTimeProvider Time, List<RailPreferences> Persisted, SessionRailViewModel Rail)
        BuildWithControls(RailPreferences? preferences = null) {
        var directory = new FakeAgentDirectory();
        var sessions = new FakeServerSessionsService();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(Noon));
        var persisted = new List<RailPreferences>();
        var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, time,
            openServerSession: _ => { }, sessions: sessions, preferences: preferences, persistPreferences: persisted.Add);
        return (directory, sessions, time, persisted, rail);
    }

    static IEnumerable<string> Labels(SessionRailViewModel rail) => rail.Groups.Select(g => g.Label);
    static IEnumerable<string> Ids(RailGroupViewModel group) => group.Sessions.Select(s => s.Id);

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_rail_is_empty_when_the_state_filter_leaves_no_rows() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, _, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                directory.Rows.AddOrUpdate(Server("ended"));
                await Assert.That(rail.IsEmpty).IsFalse();

                rail.State = RailState.Live;

                await Assert.That(rail.IsEmpty).IsTrue();
            }
        });
    }

    /// The PR tone cache reads only what this filter admits, so it must follow the state filter and
    /// the selected row the rail shows whatever the filter says.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_rail_publishes_the_rows_it_shows() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            var shown = new ReplaySubject<Func<AgentRow, bool>>(1);
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System, shownRows: shown);
            var ended = Server("ended");
            Func<AgentRow, bool>? current = null;
            using var _s = shown.Subscribe(filter => current = filter);
            await Assert.That(current!(ended)).IsTrue();

            rail.State = RailState.Live;
            await Assert.That(current(ended)).IsFalse();

            rail.OpenSessionKey = ended.Key;
            await Assert.That(current!(ended)).IsTrue();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Selecting_a_server_row_keeps_its_session_in_the_listing() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, _, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                rail.OpenSessionKey = "server:s1";
                await Assert.That(sessions.Kept).IsEqualTo("s1");
                rail.OpenSessionKey = "local:a1";
                await Assert.That(sessions.Kept).IsNull();
            }
        });
    }

    /// Two viewers in a row: the earlier one's read, however late, is not the shape to show.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_late_preferences_load_for_an_earlier_viewer_is_ignored() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var directory = new FakeAgentDirectory();
            var sessions = new FakeServerSessionsService();
            var loads = new Dictionary<string, TaskCompletionSource<RailPreferences>>();
            var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System, sessions: sessions,
                bindUserPreferences: id => (loads[id] = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task);
            using (directory) using (sessions) using (rail) {
                sessions.ViewerUserIdSubject.OnNext("u1");
                sessions.ViewerUserIdSubject.OnNext("u2");
                loads["u2"].SetResult(RailPreferences.Default with { Scope = RailScope.Team });
                await WorkspaceFixtures.WaitUntilAsync(() => rail.Scope == RailScope.Team, what: "the later viewer's shape");

                loads["u1"].SetResult(RailPreferences.Default with { Grouping = RailGrouping.Date });

                await Task.Delay(100);
                await Assert.That(rail.Scope).IsEqualTo(RailScope.Team);
                await Assert.That(rail.Grouping).IsEqualTo(RailGrouping.Repository);
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_named_viewer_applies_that_users_remembered_shape_without_persisting_it() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var directory = new FakeAgentDirectory();
            var sessions = new FakeServerSessionsService();
            var persisted = new List<RailPreferences>();
            var bound = new List<string>();
            var teams = RailPreferences.Default with { Scope = RailScope.Team, Grouping = RailGrouping.Date };
            var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System,
                sessions: sessions, persistPreferences: persisted.Add,
                bindUserPreferences: id => { bound.Add(id); return Task.FromResult(teams); });
            using (directory) using (sessions) using (rail) {
                sessions.ViewerUserIdSubject.OnNext("u1");

                await WorkspaceFixtures.WaitUntilAsync(() => rail.Scope == RailScope.Team, what: "the viewer's shape applied");
                await Assert.That(rail.Grouping).IsEqualTo(RailGrouping.Date);
                await Assert.That(sessions.Scope).IsEqualTo(RailScope.Team);
                await Assert.That(bound).IsEquivalentTo(new[] { "u1" });
                await Assert.That(persisted).IsEmpty();
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_locked_scope_stays_on_mine() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var directory = new FakeAgentDirectory();
            var sessions = new FakeServerSessionsService();
            var teams = RailPreferences.Default with { Scope = RailScope.Team, Grouping = RailGrouping.Date };
            var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System,
                sessions: sessions, preferences: teams with { Grouping = RailGrouping.Repository },
                scopeLocked: true, bindUserPreferences: _ => Task.FromResult(teams));
            using (directory) using (sessions) using (rail) {
                await Assert.That(rail.Scope).IsEqualTo(RailScope.Mine);
                await Assert.That(sessions.Scope).IsEqualTo(RailScope.Mine);
                await Assert.That(rail.CanChangeScope).IsFalse();
                await Assert.That(rail.ScopeTip).IsEqualTo(SessionRailViewModel.ScopeLockedTip);

                sessions.ViewerUserIdSubject.OnNext("u1");
                await WorkspaceFixtures.WaitUntilAsync(() => rail.Grouping == RailGrouping.Date, what: "the viewer's shape applied");
                await Assert.That(rail.Scope).IsEqualTo(RailScope.Mine);

                rail.SetScopeCommand.Execute(RailScope.Team).Subscribe();
                await Assert.That(rail.Scope).IsEqualTo(RailScope.Mine);
                await Assert.That(sessions.Scope).IsEqualTo(RailScope.Mine);
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Date_grouping_names_today_and_yesterday_and_regroups_at_midnight() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, time, _, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                directory.Rows.AddOrUpdate(Server("today", lastActivity: Noon.AddHours(-3)));
                directory.Rows.AddOrUpdate(Server("yesterday", lastActivity: Noon.AddHours(-14)));

                rail.Grouping = RailGrouping.Date;
                await Assert.That(Labels(rail)).IsEquivalentTo(["Today", "Yesterday"], CollectionOrdering.Matching);
                await Assert.That(rail.Groups[0].Kind).IsEqualTo(RailGrouping.Date);

                time.Advance(TimeSpan.FromHours(12).Add(TimeSpan.FromMinutes(1)));
                await Assert.That(Labels(rail)).IsEquivalentTo(["Yesterday", "Fri 23 Oct"], CollectionOrdering.Matching);
                await Assert.That(rail.Groups[0].RootDisplay).IsEqualTo("Yesterday");
                await Assert.That(rail.Groups[0].Tooltip).StartsWith("Yesterday");
            }
        });
    }

    /// The day key is a Gregorian date whatever calendar the user's culture counts in: it is parsed
    /// back invariantly for the label and persisted as the collapsed-group key.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Date_groups_key_on_the_gregorian_date_under_a_buddhist_calendar_culture() {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("th-TH");
        try {
            await AvaloniaSession.WithImmediateRxScheduler(async () => {
                var (directory, sessions, _, _, rail) = BuildWithControls();
                using (directory) using (sessions) using (rail) {
                    directory.Rows.AddOrUpdate(Server("today", lastActivity: Noon.AddHours(-3)));

                    rail.Grouping = RailGrouping.Date;

                    await Assert.That(rail.Groups[0].Key).IsEqualTo("day:2026-10-24");
                    await Assert.That(rail.Groups[0].Label).IsEqualTo("Today");
                }
            });
        } finally {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Status_grouping_orders_waiting_running_failed_ended_and_omits_empty_groups() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, _, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                directory.Rows.AddOrUpdate(Server("ended"));
                directory.Rows.AddOrUpdate(Local("failed", status: "Failed"));
                directory.Rows.AddOrUpdate(Local("running", awaiting: false));
                directory.Rows.AddOrUpdate(Local("waiting", awaiting: true));

                rail.Grouping = RailGrouping.Status;
                await Assert.That(Labels(rail)).IsEquivalentTo(["Waiting on you", "Running", "Failed", "Ended"], CollectionOrdering.Matching);

                directory.Rows.RemoveKey("local:failed");
                await Assert.That(Labels(rail)).IsEquivalentTo(["Waiting on you", "Running", "Ended"], CollectionOrdering.Matching);
            }
        });
    }

    /// A parent waiting on input reads Idle while a subagent still runs, and the group agrees with it.
    [Test]
    public async Task Status_grouping_keeps_a_waiting_parent_with_a_live_subagent_waiting_on_you() {
        var row = Local("parent", awaiting: true) with { LiveSubagents = 1 };

        await Assert.That(SessionStatusDots.Label(row)).IsEqualTo("Idle");
        await Assert.That(SessionRailViewModel.GroupKey(row, RailGrouping.Status, TimeZoneInfo.Utc))
            .IsEqualTo("status:0");
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task None_grouping_is_one_headerless_group() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, _, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                directory.Rows.AddOrUpdate(Server("e1"));
                directory.Rows.AddOrUpdate(Local("a1"));

                rail.Grouping = RailGrouping.None;
                var group = rail.Groups.Single();
                await Assert.That(group.ShowsHeader).IsFalse();
                await Assert.That(group.Sessions.Count).IsEqualTo(2);
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Sort_by_title_ascending_orders_within_a_group_and_descending_flips_it() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, _, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                directory.Rows.AddOrUpdate(Server("1", title: "b"));
                directory.Rows.AddOrUpdate(Server("2", title: "A"));
                directory.Rows.AddOrUpdate(Server("3", title: "c"));

                rail.Sort = RailSort.Title;
                rail.Descending = false;
                await Assert.That(Ids(rail.Groups.Single())).IsEquivalentTo(["2", "1", "3"], CollectionOrdering.Matching);
                rail.Descending = true;
                await Assert.That(Ids(rail.Groups.Single())).IsEquivalentTo(["3", "1", "2"], CollectionOrdering.Matching);
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Last_updated_sort_uses_last_activity_then_created() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, _, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                directory.Rows.AddOrUpdate(Server("s1", lastActivity: Noon.AddHours(-2)));
                directory.Rows.AddOrUpdate(Server("s2", lastActivity: Noon.AddHours(-1)));
                directory.Rows.AddOrUpdate(Local("a1", created: Noon));

                await Assert.That(Ids(rail.Groups.Single())).IsEquivalentTo(["a1", "s2", "s1"], CollectionOrdering.Matching);
                rail.Descending = false;
                await Assert.That(Ids(rail.Groups.Single())).IsEquivalentTo(["s1", "s2", "a1"], CollectionOrdering.Matching);
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Needs_you_sort_ranks_attention_first_then_last_updated_within_a_rank() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var pending = new BehaviorSubject<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal) { "asks" });
            using var directory = new FakeAgentDirectory();
            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(Noon));
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, time, agentsWithPending: pending,
                preferences: RailPreferences.Default with { Sort = RailSort.NeedsYou });
            directory.Rows.AddOrUpdate([
                Server("old-done", lastActivity: Noon.AddHours(-3)),
                Server("new-done", lastActivity: Noon.AddMinutes(-1)),
                Local("working", awaiting: false, created: Noon.AddMinutes(-2)),
                Local("idle", status: "Idle", created: Noon.AddMinutes(-3)),
                Local("failed", status: "Failed", created: Noon.AddHours(-5)),
                Local("asks", created: Noon.AddHours(-6)),
                Local("prompted", awaiting: true, created: Noon.AddHours(-7)),
                Local("resuming", status: "Resuming", awaiting: true, created: Noon.AddHours(-8)),
            ]);

            await Assert.That(Ids(rail.Groups.Single()))
                .IsEquivalentTo(["asks", "prompted", "failed", "new-done", "working", "idle", "old-done", "resuming"], CollectionOrdering.Matching)
                .Because("a live prompt waiting on the user ranks with a question, a resuming row's remembered one does not");

            rail.Descending = false;
            await Assert.That(Ids(rail.Groups.Single()))
                .IsEquivalentTo(["prompted", "asks", "failed", "resuming", "old-done", "idle", "working", "new-done"], CollectionOrdering.Matching)
                .Because("the direction orders rows within a rank, never the ranks");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Needs_you_sort_moves_a_row_when_its_status_changes_without_a_row_update() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var pending = new BehaviorSubject<IReadOnlySet<string>>(FrozenSet<string>.Empty);
            using var answers = new BehaviorSubject<IReadOnlySet<string>>(FrozenSet<string>.Empty);
            using var directory = new FakeAgentDirectory();
            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(Noon));
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, time,
                agentsWithPending: pending, agentsAwaitingAnswer: answers,
                preferences: RailPreferences.Default with { Sort = RailSort.NeedsYou });
            directory.Rows.AddOrUpdate([
                Local("a", awaiting: false, created: Noon),
                Local("b", awaiting: false, created: Noon.AddHours(-1)),
                Local("c", awaiting: false, created: Noon.AddHours(-2)),
            ]);
            await Assert.That(Ids(rail.Groups.Single())).IsEquivalentTo(["a", "b", "c"], CollectionOrdering.Matching);

            pending.OnNext(new HashSet<string>(StringComparer.Ordinal) { "c" });
            await Assert.That(Ids(rail.Groups.Single())).IsEquivalentTo(["c", "a", "b"], CollectionOrdering.Matching);

            answers.OnNext(new HashSet<string>(StringComparer.Ordinal) { "b" });
            await Assert.That(Ids(rail.Groups.Single())).IsEquivalentTo(["b", "c", "a"], CollectionOrdering.Matching)
                .Because("an answer to read ranks with a question, then the newer row leads");

            pending.OnNext(FrozenSet<string>.Empty);
            answers.OnNext(FrozenSet<string>.Empty);
            await Assert.That(Ids(rail.Groups.Single())).IsEquivalentTo(["a", "b", "c"], CollectionOrdering.Matching);

            rail.Sort = RailSort.LastUpdated;
            pending.OnNext(new HashSet<string>(StringComparer.Ordinal) { "c" });
            rail.Sort = RailSort.NeedsYou;
            await Assert.That(Ids(rail.Groups.Single())).IsEquivalentTo(["c", "a", "b"], CollectionOrdering.Matching)
                .Because("a status that changed under another sort counts once Needs you is chosen again");
            pending.OnNext(FrozenSet<string>.Empty);
            await Assert.That(Ids(rail.Groups.Single())).IsEquivalentTo(["a", "b", "c"], CollectionOrdering.Matching);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Choosing_needs_you_sort_names_it_and_persists_it() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, persisted, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                await rail.SetSortCommand.Execute(RailSort.NeedsYou);

                await Assert.That(rail.IsSortedByNeedsYou).IsTrue();
                await Assert.That(persisted[^1].Sort).IsEqualTo(RailSort.NeedsYou);
                await Assert.That(rail.FiltersDiffer).IsTrue();
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Live_filter_hides_ended_rows_except_the_selected_one() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, _, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                directory.Rows.AddOrUpdate(Local("a1"));
                directory.Rows.AddOrUpdate(Server("e1"));
                directory.Rows.AddOrUpdate(Server("e2"));

                rail.State = RailState.Live;
                await Assert.That(Ids(rail.Groups.Single())).IsEquivalentTo(["a1"]);
                rail.OpenSessionKey = "server:e1";
                await Assert.That(Ids(rail.Groups.Single()).OrderBy(id => id, StringComparer.Ordinal)).IsEquivalentTo(["a1", "e1"], CollectionOrdering.Matching);

                rail.State = RailState.Ended;
                await Assert.That(Ids(rail.Groups.Single()).OrderBy(id => id, StringComparer.Ordinal)).IsEquivalentTo(["e1", "e2"], CollectionOrdering.Matching);
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Live_not_shown_renders_the_remainder_line() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, _, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                await Assert.That(rail.LiveNotShownText).IsNull();
                sessions.LiveNotShownSubject.OnNext(100);
                await Assert.That(rail.LiveNotShownText).IsEqualTo("100 more live sessions · narrow the scope");
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Changing_a_control_persists_the_preferences_and_scope_reaches_the_service() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, persisted, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                directory.Rows.AddOrUpdate(Local("a1"));

                rail.Scope = RailScope.Team;
                await Assert.That(persisted[^1].Scope).IsEqualTo(RailScope.Team);
                await Assert.That(sessions.Scope).IsEqualTo(RailScope.Team);

                rail.Grouping = RailGrouping.Date;
                await Assert.That(persisted[^1].Grouping).IsEqualTo(RailGrouping.Date);

                await rail.Groups.Single().ToggleCommand.Execute();
                await Assert.That(persisted[^1].Collapsed).IsEquivalentTo([rail.Groups.Single().Key]);
                await Assert.That(rail.Preferences).IsEqualTo(persisted[^1]);
            }
        });
    }

    /// One open group is enough to fold them all; once none is open the same command opens every one, persisting once per press.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Toggling_all_folds_every_group_while_any_is_open_then_opens_them_all() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, persisted, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                rail.Grouping = RailGrouping.Date;
                directory.Rows.AddOrUpdate([Local("a1"), Local("a2", created: Noon.AddDays(-10))]);
                await Assert.That(rail.Groups.Count).IsEqualTo(2);
                await rail.Groups[0].ToggleCommand.Execute();
                await Assert.That(rail.AnyExpanded).IsTrue();

                var writes = persisted.Count;
                await rail.ToggleAllExpandedCommand.Execute();
                await Assert.That(rail.Groups.Any(group => group.IsExpanded)).IsFalse();
                await Assert.That(rail.AnyExpanded).IsFalse();
                await Assert.That(persisted.Count).IsEqualTo(writes + 1);
                await Assert.That(persisted[^1].Collapsed).IsEquivalentTo(rail.Groups.Select(group => group.Key));

                await rail.ToggleAllExpandedCommand.Execute();
                await Assert.That(rail.Groups.All(group => group.IsExpanded)).IsTrue();
                await Assert.That(persisted[^1].Collapsed).IsEmpty();
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Apply_preferences_rearranges_without_persisting() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, persisted, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                directory.Rows.AddOrUpdate(Server("e1"));

                rail.ApplyPreferences(new RailPreferences(RailScope.Team, RailState.Ended, RailGrouping.Date, RailSort.Title, false, []));

                await Assert.That(rail.Grouping).IsEqualTo(RailGrouping.Date);
                await Assert.That(rail.Sort).IsEqualTo(RailSort.Title);
                await Assert.That(rail.Descending).IsFalse();
                await Assert.That(sessions.Scope).IsEqualTo(RailScope.Team);
                await Assert.That(Labels(rail)).IsEquivalentTo(["Today"]);
                await Assert.That(persisted).IsEmpty();
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Initial_preferences_shape_the_rail_and_remember_collapsed_groups() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var prefs = new RailPreferences(RailScope.Mine, RailState.All, RailGrouping.Repository, RailSort.Created, true, ["repo:kurrent-io/kcap-cli"]);
            var (directory, sessions, _, _, rail) = BuildWithControls(prefs);
            using (directory) using (sessions) using (rail) {
                directory.Rows.AddOrUpdate(Local("a1"));

                await Assert.That(rail.Sort).IsEqualTo(RailSort.Created);
                await Assert.That(rail.Groups.Single().IsExpanded).IsFalse();
            }
        });
    }

    // ── work items ─────────────────────────────────────────────────────────────────────────────

    static RepoSessionDto Tracked(string id, string? workItem, DateTime lastActivity, string status = "ended", DateTime? workItemCreated = null) => new() {
        SessionId = id, Status = status, Vendor = "claude", Title = id,
        Owner = new() { UserId = "me", DisplayName = "Alexey" },
        StartedAt = new DateTimeOffset(lastActivity.AddHours(-1)), LastActivityAt = new DateTimeOffset(lastActivity),
        EndedAt = status == "ended" ? new DateTimeOffset(lastActivity) : null,
        Repo = new() { Hash = "h", Owner = "kurrent-io", Name = "kcap-cli" },
        WorkItem = workItem is null ? null : new() { WorkItemId = workItem, Title = workItem, CreatedAt = workItemCreated is { } at ? new DateTimeOffset(at) : null },
    };

    static (FakeAgentDirectory Directory, FakeServerSessionsService Sessions, SessionRailViewModel Rail) BuildWithWorkItems(
            Func<string, string, Task<bool>>? fileSession = null, Func<string, string, Task<bool>>? unfileSession = null,
            Func<AgentRow, string, CancellationToken, Task<SessionRenameResult>>? renameSession = null,
            Func<AgentRow, bool>? canRenameSession = null, Func<string, string, Task<bool>>? renameWorkItem = null,
            IAppNotifier? notifier = null, Func<string, string, Task<string?>>? createWorkItem = null,
            Action<string>? openWorkItem = null, Func<string, string, string?, Task<string?>>? createProjectWorkItem = null,
            IReadOnlyList<RailWorkItem>? alsoListed = null) {
        var directory = new FakeAgentDirectory();
        var sessions = new FakeServerSessionsService();
        sessions.ViewerIdsSubject.OnNext(FrozenSet.Create(StringComparer.Ordinal, "me"));
        var rail = new SessionRailViewModel(directory, _ => { }, _ => { },
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(Noon)),
            openServerSession: _ => { }, sessions: sessions,
            preferences: RailPreferences.Default with { Project = new RailProject("p", "P", ["h"]) },
            readWorkItems: (_, _) => Task.FromResult<RailWorkItems?>(new(true, [.. ServerWorkItems(sessions), .. alsoListed ?? []])),
            workItemsChanged: sessions.Snapshots.Select(_ => System.Reactive.Unit.Default),
            fileSession: fileSession, unfileSession: unfileSession, renameSession: renameSession, canRenameSession: canRenameSession, renameWorkItem: renameWorkItem,
            notifier: notifier, createWorkItem: createWorkItem, openWorkItem: openWorkItem, createProjectWorkItem: createProjectWorkItem);
        return (directory, sessions, rail);
    }

    // The server's side: every work item a listed session sits in, newest created first.
    static IReadOnlyList<RailWorkItem> ServerWorkItems(FakeServerSessionsService sessions) =>
        [.. sessions.LiveCache.Items.Concat(sessions.EndedCache.Items).Where(dto => dto.WorkItem is not null)
            .GroupBy(dto => dto.WorkItem!.WorkItemId, StringComparer.Ordinal)
            .OrderByDescending(item => item.First().WorkItem!.CreatedAt).ThenBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => new RailWorkItem(item.Key, item.First().WorkItem!.Title, 0, 0,
                item.ToFrozenDictionary(dto => dto.SessionId, _ => RailWorkItem.NoPart, StringComparer.Ordinal),
                [.. item.OrderByDescending(dto => dto.LastActivityAt)
                    .Select(dto => new WorkItemSessionDto { SessionId = dto.SessionId, Owner = dto.Owner, LastActivityAt = dto.LastActivityAt })]))];

    static RailWorkItem Empty(string id) => new(id, id, 0, 0, FrozenDictionary<string, string>.Empty, []);

    static void List(FakeAgentDirectory directory, FakeServerSessionsService sessions, params RepoSessionDto[] listed) {
        foreach (var dto in listed) {
            (dto.Status == "active" ? sessions.LiveCache : sessions.EndedCache).AddOrUpdate(dto);
            directory.Rows.AddOrUpdate(AgentRow.FromServer(dto, hostedPresentation: false));
        }
    }

    /// A work item renamed from its header shows its new title at once and keeps it while a listing still carries the old one.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_renamed_work_item_shows_its_new_title_ahead_of_the_listing() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var calls = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var (directory, sessions, rail) = BuildWithWorkItems(
                renameWorkItem: (item, title) => { calls.Enqueue($"{item} {title}"); return Task.FromResult(true); });
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, Tracked("a", "WI-1", Noon.AddHours(-1)));
                var header = rail.Groups.Single(g => g.WorkItemId == "WI-1");

                rail.MenuFor(header).Single(item => item.Label == "Rename").Run();
                var editor = header.TitleEditor!;
                await Assert.That(editor.Draft).IsEqualTo("WI-1");
                editor.Draft = "Checkout";
                await editor.SaveCommand.Execute();
                List(directory, sessions, Tracked("a", "WI-1", Noon.AddHours(-1)));
                await WorkspaceFixtures.WaitUntilAsync(() => !calls.IsEmpty, what: "the rename sent");

                await Assert.That(calls).IsEquivalentTo(["WI-1 Checkout"]);
                await Assert.That(header.TitleEditor).IsNull();
                await Assert.That(rail.Groups.Single(g => g.WorkItemId == "WI-1").Label).IsEqualTo("Checkout");
            }
        });
    }

    /// A rename the server refuses puts the old title back and says so.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_refused_rename_puts_the_old_title_back() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var refusal = new TaskCompletionSource<bool>();
            var notifier = new RecordingNotifier();
            var (directory, sessions, rail) = BuildWithWorkItems(renameWorkItem: (_, _) => refusal.Task, notifier: notifier);
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, Tracked("a", "WI-1", Noon.AddHours(-1)));
                RailGroupViewModel Header() => rail.Groups.Single(g => g.WorkItemId == "WI-1");

                rail.MenuFor(Header()).Single(item => item.Label == "Rename").Run();
                Header().TitleEditor!.Draft = "Checkout";
                await Header().TitleEditor!.SaveCommand.Execute();
                await Assert.That(Header().Label).IsEqualTo("Checkout");
                refusal.SetResult(false);
                await WorkspaceFixtures.WaitUntilAsync(() => notifier.Notified.Count > 0, what: "the refusal settled");

                await Assert.That(Header().Label).IsEqualTo("WI-1");
                await Assert.That(notifier.Notified).IsEquivalentTo(["Couldn't rename the work item"]);
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_refused_session_rename_leaves_a_later_one_in_place() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var refusal = new TaskCompletionSource<SessionRenameResult>();
            var notifier = new RecordingNotifier();
            var (directory, sessions, rail) = BuildWithWorkItems(notifier: notifier, canRenameSession: _ => true,
                renameSession: (_, title, _) => title == "First" ? refusal.Task : Task.FromResult(new SessionRenameResult(true, title, null)));
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, Tracked("a", null, Noon.AddHours(-1)));
                RailSessionViewModel Row() => rail.Groups.SelectMany(g => g.Sessions).Single();
                foreach (var title in new[] { "First", "Second" }) {
                    rail.MenuFor(Row()).Single(item => item.Label == "Rename").Run();
                    Row().TitleEditor!.Draft = title;
                    await Row().TitleEditor!.SaveCommand.Execute();
                }

                refusal.SetResult(new SessionRenameResult(false, null, null));
                await WorkspaceFixtures.WaitUntilAsync(() => notifier.Notified.Count > 0, what: "the refusal settled");

                await Assert.That(Row().Primary).IsEqualTo("Second");
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_work_item_lists_the_viewers_session_from_a_repository_outside_the_project() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, rail) = BuildWithWorkItems();
            using (directory) using (sessions) using (rail) {
                var elsewhere = new RepoSessionRepositoryDto { Hash = "other", Owner = "kurrent-io", Name = "docs" };
                List(directory, sessions, Tracked("a", "WI-1", Noon.AddHours(-1)) with { Repo = elsewhere },
                    Tracked("loose", null, Noon.AddHours(-2)) with { Repo = elsewhere });

                await Assert.That(Ids(rail.WorkItemGroups.Single())).IsEquivalentTo(["a"]);
                await Assert.That(rail.SessionGroups).IsEmpty();
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Changing_the_grouping_keeps_a_session_unread() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
            static AgentRow Agent(bool awaitingInput) =>
                AgentRow.FromLocal(Dto("a", "/repo") with { AwaitingInput = awaitingInput }, new RepoIdentity("path:/repo", "repo"));
            directory.Rows.AddOrUpdate(Agent(awaitingInput: false));
            directory.Rows.AddOrUpdate(Agent(awaitingInput: true));
            await Assert.That(rail.Groups.Single().Sessions.Single().IsUnread).IsTrue();

            rail.Grouping = RailGrouping.Date;

            await Assert.That(rail.Groups.Single().Sessions.Single().IsUnread).IsTrue();
        });
    }

    /// A work item removed from the sidebar takes its sessions with it, including one filed under it later, and stays
    /// removed across preferences until restored.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_work_item_removed_from_the_sidebar_leaves_with_its_sessions() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, rail) = BuildWithWorkItems();
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, Tracked("a", "WI-1", Noon.AddHours(-1)), Tracked("b", "WI-1", Noon.AddHours(-2)));

                rail.MenuFor(rail.Groups.Single(g => g.WorkItemId == "WI-1")).Single(item => item.Label == "Remove from sidebar").Run();
                List(directory, sessions, Tracked("c", "WI-1", Noon.AddMinutes(-5)));

                await Assert.That(rail.Groups).IsEmpty();
                await Assert.That(rail.Preferences.Removed).IsEquivalentTo([SessionRailViewModel.WorkItemKey("WI-1")]);
                await Assert.That(rail.RestoreRemovedText).IsEqualTo("Show 1 removed work item");
                rail.RestoreRemovedCommand.Execute().Subscribe();
                await Assert.That(rail.Groups.Single(g => g.WorkItemId == "WI-1").Sessions).Count().IsEqualTo(3);
            }
        });
    }

    /// Rename is offered only on a session the app says can be renamed, and renames that row.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Rename_is_offered_only_on_a_session_that_can_be_renamed() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var calls = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var (directory, sessions, rail) = BuildWithWorkItems(renameSession: (row, title, _) => {
                calls.Enqueue($"{row.SessionId} {title}");
                return Task.FromResult(new SessionRenameResult(true, title, null));
            }, canRenameSession: row => row.SessionId == "mine");
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, Tracked("mine", null, Noon.AddHours(-1)), Tracked("theirs", null, Noon.AddHours(-2)));
                RailSessionViewModel Row(string id) => rail.Groups.SelectMany(g => g.Sessions).Single(s => s.Row.SessionId == id);

                await Assert.That(rail.MenuFor(Row("theirs")).Select(item => item.Label)).DoesNotContain("Rename");
                rail.MenuFor(Row("mine")).Single(item => item.Label == "Rename").Run();
                var editor = Row("mine").TitleEditor!;
                editor.Draft = "Checkout";
                await editor.SaveCommand.Execute();
                await WorkspaceFixtures.WaitUntilAsync(() => !calls.IsEmpty, what: "the rename sent");

                await Assert.That(calls).IsEquivalentTo(["mine Checkout"]);
                await Assert.That(Row("mine").TitleEditor).IsNull();
                await Assert.That(Row("mine").Primary).IsEqualTo("Checkout");
            }
        });
    }

    /// Convert is offered only on a session in no work item, and once converted the session is not offered it again;
    /// a refusal says so.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Convert_to_work_item_is_offered_only_on_a_session_in_no_work_item() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var calls = new List<string>();
            var notifier = new RecordingNotifier();
            var (directory, sessions, rail) = BuildWithWorkItems(notifier: notifier, createWorkItem: (id, title) => {
                calls.Add($"{id} {title}");
                return Task.FromResult<string?>(id == "loose" ? "WI-9" : null);
            });
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, Tracked("filed", "WI-1", Noon.AddHours(-1)), Tracked("loose", null, Noon.AddHours(-2)), Tracked("refused", null, Noon.AddHours(-3)));
                RailSessionViewModel Row(string id) => rail.Groups.SelectMany(g => g.Sessions).Single(s => s.Row.SessionId == id);
                const string convert = "Convert to work item";

                await Assert.That(rail.MenuFor(Row("filed")).Select(item => item.Label)).DoesNotContain(convert);
                rail.MenuFor(Row("loose")).Single(item => item.Label == convert).Run();
                rail.MenuFor(Row("refused")).Single(item => item.Label == convert).Run();

                await Assert.That(calls).IsEquivalentTo(["loose loose", "refused refused"]);
                await Assert.That(rail.MenuFor(Row("loose")).Select(item => item.Label)).DoesNotContain(convert);
                await Assert.That(rail.MenuFor(Row("refused")).Select(item => item.Label)).Contains(convert);
                await Assert.That(notifier.Notified).IsEquivalentTo(["Couldn't convert the session to a work item"]);
            }
        });
    }

    /// A new work item is created in the rail's project with its working directory, opened, and listed before it has a
    /// session, while another session-less work item stays out; a refused one says so and gives the title and directory back.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_new_work_item_is_created_in_the_rails_project_and_opened() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var calls = new List<string>();
            var opened = new List<string>();
            var notifier = new RecordingNotifier();
            var (directory, sessions, rail) = BuildWithWorkItems(notifier: notifier, openWorkItem: opened.Add,
                createProjectWorkItem: (project, title, workingDirectory) => {
                    calls.Add($"{project} {title} {workingDirectory}");
                    return Task.FromResult<string?>(title == "Faster checkout" ? "WI-9" : null);
                },
                alsoListed: [Empty("WI-9"), Empty("WI-8")]);
            using (directory) using (sessions) using (rail) {
                await Assert.That(rail.OffersCreateWorkItem).IsTrue();
                await Assert.That(rail.WorkItemGroups).IsEmpty();

                rail.NewWorkItemTitle = "  Faster checkout ";
                rail.NewWorkItemDirectory = "/src/shop";
                rail.CreateWorkItemCommand.Execute().Subscribe();
                await Assert.That(rail.NewWorkItemDirectory).IsNull();
                rail.NewWorkItemTitle = "Refused";
                rail.NewWorkItemDirectory = "/src/other";
                rail.CreateWorkItemCommand.Execute().Subscribe();

                await Assert.That(calls).IsEquivalentTo(["p Faster checkout /src/shop", "p Refused /src/other"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
                await Assert.That(opened).IsEquivalentTo(["WI-9"]);
                await Assert.That(rail.WorkItemGroups.Select(group => group.Label)).IsEquivalentTo(["WI-9"]);
                await Assert.That(rail.Preferences.Created).IsEquivalentTo(["WI-9"]);
                await Assert.That(notifier.Notified).IsEquivalentTo(["Couldn't create the work item"]);
                await Assert.That(rail.NewWorkItemTitle).IsEqualTo("Refused");
                await Assert.That(rail.NewWorkItemDirectory).IsEqualTo("/src/other");
            }
        });
    }

    /// A work item holding none of the viewer's sessions is listed when the viewer created it, however long ago and
    /// wherever they created it; one someone else or kcap created stays out.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_empty_work_item_the_viewer_created_is_listed() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var now = new DateTimeOffset(Noon);
            var (directory, sessions, rail) = BuildWithWorkItems(alsoListed: [
                Empty("WI-1") with { CreatedBy = "me", CreatedAt = now.AddDays(-1) },
                Empty("WI-2") with { CreatedBy = "me", CreatedAt = now.AddDays(-4) },
                Empty("WI-3") with { CreatedBy = "them", CreatedAt = now.AddDays(-1) },
                Empty("WI-4") with { CreatedAt = now.AddDays(-1) }]);
            using (directory) using (sessions) using (rail)
                await Assert.That(rail.WorkItemGroups.Select(group => group.Label)).IsEquivalentTo(["WI-1", "WI-2"]);
        });
    }

    /// A row dropped on another work item is filed there, dropped out it leaves its work item, and where it already is nothing happens.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Dropping_a_row_files_it_under_a_work_item_or_out_of_one() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var calls = new List<string>();
            var (directory, sessions, rail) = BuildWithWorkItems(
                (item, id) => { calls.Add($"file {item} {id}"); return Task.FromResult(true); },
                (item, id) => { calls.Add($"unfile {item} {id}"); return Task.FromResult(true); });
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, Tracked("a", "WI-1", Noon.AddHours(-1)), Tracked("b", "WI-2", Noon.AddHours(-2)),
                    Tracked("loose", null, Noon.AddHours(-3)));
                rail.DropOn(["a"], "WI-2")!();
                rail.DropOn(["a"], null)!();
                rail.DropOn(["loose"], "WI-1")!();

                await Assert.That(rail.DropOn(["b"], "WI-2") is null).IsTrue();
                await Assert.That(rail.DropOn(["loose"], "WI-1") is null).IsTrue();
                await Assert.That(rail.DropOn(["a"], null) is null).IsTrue();
                await Assert.That(calls).IsEquivalentTo(["file WI-2 a", "unfile WI-2 a", "file WI-1 loose"],
                    TUnit.Assertions.Enums.CollectionOrdering.Matching);
            }
        });
    }

    /// Every work item holding the viewer's sessions heads the rail however long ago they were worked on; the sessions
    /// the rail does not list still count for its page.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Work_items_holding_the_viewers_sessions_head_the_rail_however_old() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, rail) = BuildWithWorkItems();
            using (directory) using (sessions) using (rail) {
                sessions.EndedCache.AddOrUpdate(Tracked("unlisted", "WI-2", Noon.AddDays(-20)));
                List(directory, sessions, Tracked("old", "WI-1", Noon.AddDays(-10)), Tracked("listed", "WI-2", Noon.AddDays(-30)));

                await Assert.That(rail.WorkItemGroups.Select(g => g.Label)).IsEquivalentTo(["WI-1", "WI-2"]);
                await Assert.That(rail.SessionGroups.SelectMany(Ids)).IsEmpty();
                var item = rail.WorkItemGroups.Single(g => g.Label == "WI-2");
                await Assert.That(Ids(item)).IsEquivalentTo(["listed"]);
                await Assert.That(item.MoreText).IsEqualTo("1 more");
            }
        });
    }

    /// The rail lists at most five work items, the latest worked on first whatever order the server sends, and offers the
    /// rest through View all; a work item left out leaves its sessions among the rest.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_rail_lists_the_five_latest_work_items_and_offers_the_rest() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, rail) = BuildWithWorkItems();
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, [.. Enumerable.Range(1, 5).Select(i =>
                    Tracked($"s{i}", $"WI-{i}", Noon.AddDays(-i), workItemCreated: Noon.AddDays(i)))]);
                await Assert.That(rail.ShowsViewAllWorkItems).IsFalse();

                List(directory, sessions, Tracked("s6", "WI-6", Noon.AddDays(-6), workItemCreated: Noon.AddDays(6)));

                await Assert.That(rail.WorkItemGroups.Select(g => g.Label)).IsEquivalentTo(["WI-1", "WI-2", "WI-3", "WI-4", "WI-5"],
                    TUnit.Assertions.Enums.CollectionOrdering.Matching);
                await Assert.That(rail.ShowsViewAllWorkItems).IsTrue();
                await Assert.That(rail.SessionGroups.SelectMany(Ids)).IsEquivalentTo(["s6"]);
            }
        });
    }

    /// The work items' fold-all opens every work item while none is open, then folds them all, leaving the session groups alone.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Toggling_all_work_items_opens_then_folds_only_the_work_items() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, rail) = BuildWithWorkItems();
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, Tracked("a", "WI-1", Noon), Tracked("b", "WI-2", Noon));
                directory.Rows.AddOrUpdate(Local("loose"));
                await Assert.That(rail.WorkItemGroups.Count).IsEqualTo(2);
                await Assert.That(rail.AnyWorkItemExpanded).IsFalse();
                var sessionsOpen = rail.SessionGroups.Select(group => group.IsExpanded).ToList();

                await rail.ToggleAllWorkItemsExpandedCommand.Execute();
                await Assert.That(rail.WorkItemGroups.All(group => group.IsExpanded)).IsTrue();
                await Assert.That(rail.AnyWorkItemExpanded).IsTrue();

                await rail.ToggleAllWorkItemsExpandedCommand.Execute();
                await Assert.That(rail.WorkItemGroups.Any(group => group.IsExpanded)).IsFalse();
                await Assert.That(rail.SessionGroups.Select(group => group.IsExpanded)).IsEquivalentTo(sessionsOpen);
            }
        });
    }

    /// Empty work items have no disclosure chevron to toggle, so the section's fold-all stays disabled until one holds a session.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task CanFoldWorkItems_is_false_until_a_work_item_has_sessions() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, rail) = BuildWithWorkItems(alsoListed: [Empty("WI-empty") with { CreatedBy = "me" }]);
            using (directory) using (sessions) using (rail) {
                await Assert.That(rail.WorkItemGroups.Count).IsEqualTo(1);
                await Assert.That(rail.CanFoldWorkItems).IsFalse();

                List(directory, sessions, Tracked("a", "WI-1", Noon));
                await Assert.That(rail.CanFoldWorkItems).IsTrue();
            }
        });
    }

    /// A work item shows the viewer's latest sessions in it, so an older one the session list pages in stays counted
    /// rather than joining it, the latest it has not paged in are asked for on their own, and a teammate's stays among
    /// the sessions.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_work_item_shows_its_latest_sessions_whatever_the_list_paged_in() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, rail) = BuildWithWorkItems();
            using (directory) using (sessions) using (rail) {
                foreach (var i in Enumerable.Range(2, 4)) sessions.EndedCache.AddOrUpdate(Tracked($"u{i}", "WI-1", Noon.AddHours(-i)));
                List(directory, sessions, Tracked("recent", "WI-1", Noon.AddHours(-1)), Tracked("older", "WI-1", Noon.AddDays(-1)),
                    Tracked("theirs", "WI-1", Noon) with { Owner = new() { UserId = "teammate" } });

                await Assert.That(Ids(rail.WorkItemGroups.Single())).IsEquivalentTo(["recent"]);
                await Assert.That(rail.SessionGroups.SelectMany(Ids)).IsEquivalentTo(["theirs"]);
                await Assert.That(sessions.Included.Keys).IsEquivalentTo(["recent", "u2", "u3", "u4", "u5"]);
            }
        });
    }

    /// A session in a work item sits only under it, and the Status filter, which is the sessions section's, leaves it there.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_work_items_sessions_sit_under_it_whatever_the_status_filter() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, rail) = BuildWithWorkItems();
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, Tracked("filed", "WI-1", Noon.AddHours(-1)), Tracked("loose", null, Noon.AddHours(-2)));

                rail.State = RailState.Live;

                await Assert.That(Ids(rail.WorkItemGroups.Single())).IsEquivalentTo(["filed"]);
                await Assert.That(rail.SessionGroups.SelectMany(Ids)).IsEmpty();
                rail.State = RailState.All;
                await Assert.That(rail.SessionGroups.SelectMany(Ids)).IsEquivalentTo(["loose"]);
            }
        });
    }

    /// A dropped row moves into its work item, opened, before the server answers, and moves back when the server refuses the drop.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_drop_shows_at_once_and_a_refused_one_moves_back() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var answer = new TaskCompletionSource<bool>();
            var (directory, sessions, rail) = BuildWithWorkItems((_, _) => answer.Task);
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, Tracked("a", "WI-1", Noon.AddHours(-1)), Tracked("loose", null, Noon.AddHours(-3)));
                rail.DropOn(["loose"], "WI-1")!();
                var shown = Ids(rail.Groups.Single(g => g.WorkItemId == "WI-1")).ToList();
                var expanded = rail.Groups.Single(g => g.WorkItemId == "WI-1").IsExpanded;
                answer.SetResult(false);

                await Assert.That(shown).Contains("loose");
                await Assert.That(expanded).IsTrue();
                await Assert.That(Ids(rail.Groups.Single(g => g.WorkItemId == "WI-1"))).DoesNotContain("loose");
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_refused_drop_leaves_a_later_drop_in_place() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var first = new TaskCompletionSource<bool>();
            var later = new TaskCompletionSource<bool>();
            var answers = new Queue<Task<bool>>([first.Task, later.Task]);
            var (directory, sessions, rail) = BuildWithWorkItems((_, _) => answers.Dequeue(), (_, _) => Task.FromResult(true));
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, Tracked("a", "WI-1", Noon.AddHours(-1)), Tracked("loose", null, Noon.AddHours(-3)));
                rail.DropOn(["loose"], "WI-1")!();
                rail.DropOn(["loose"], null)!();
                rail.DropOn(["loose"], "WI-1")!();

                first.SetResult(false);
                await Assert.That(Ids(rail.Groups.Single(g => g.WorkItemId == "WI-1"))).Contains("loose");

                later.SetResult(false);
                await WorkspaceFixtures.WaitUntilAsync(() => !Ids(rail.Groups.Single(g => g.WorkItemId == "WI-1")).Contains("loose"),
                    what: "the later refused drop moved back");
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_refused_drop_goes_back_to_the_last_accepted_one() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var refusal = new TaskCompletionSource<bool>();
            var answers = new Queue<Task<bool>>([Task.FromResult(true), refusal.Task]);
            var (directory, sessions, rail) = BuildWithWorkItems((_, _) => answers.Dequeue(), (_, _) => Task.FromResult(true));
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, Tracked("a", "WI-1", Noon.AddHours(-1)), Tracked("b", "WI-2", Noon.AddHours(-2)), Tracked("loose", null, Noon.AddHours(-3)));
                bool Holds(string workItem) => Ids(rail.Groups.Single(g => g.WorkItemId == workItem)).Contains("loose");
                rail.DropOn(["loose"], "WI-1")!();
                rail.DropOn(["loose"], "WI-2")!();
                await Assert.That(Holds("WI-2")).IsTrue();

                refusal.SetResult(false);
                await WorkspaceFixtures.WaitUntilAsync(() => Holds("WI-1"), what: "the refused drop moved back");
                await Assert.That(Holds("WI-2")).IsFalse();
            }
        });
    }

    /// A read that changes a work item but not the order of work items leaves the groups in place rather than rebuilding them.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_work_item_change_that_keeps_their_order_does_not_rebuild_the_groups() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, rail) = BuildWithWorkItems();
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, Tracked("a", "WI-1", Noon.AddHours(-1)), Tracked("b", "WI-2", Noon.AddHours(-2)));
                var resets = 0;
                ((System.Collections.Specialized.INotifyCollectionChanged)rail.WorkItemGroups).CollectionChanged += (_, e) => {
                    if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
                };

                List(directory, sessions, Tracked("c", "WI-2", Noon.AddHours(-3)));

                await Assert.That(Ids(rail.Groups.Single(g => g.Label == "WI-2"))).Contains("c");
                await Assert.That(resets).IsEqualTo(0);
            }
        });
    }

    /// A work item shows its five most recent sessions plus any live or open one, and counts the rest for its page.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_work_item_shows_its_recent_live_and_open_sessions() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, rail) = BuildWithWorkItems();
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, [
                    .. Enumerable.Range(1, 8).Select(i => Tracked($"s{i}", "WI-1", Noon.AddHours(-i))),
                    Tracked("live", "WI-1", Noon.AddDays(-1), status: "active"),
                ]);
                rail.OpenSessionKey = "server:s8";

                var group = rail.Groups.Single(g => g.IsWorkItem);
                await Assert.That(Ids(group)).IsEquivalentTo(new[] { "s1", "s2", "s3", "s4", "s5", "live", "s8" });
                await Assert.That(group.MoreText).IsEqualTo("2 more");
            }
        });
    }

    /// A work item's page over the open session selects the work item's row, and the session row
    /// stays listed without reading selected until the page closes.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_open_work_item_page_selects_its_row_over_the_open_session() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, rail) = BuildWithWorkItems();
            using (directory) using (sessions) using (rail) {
                List(directory, sessions, [.. Enumerable.Range(1, 8).Select(i => Tracked($"s{i}", "WI-1", Noon.AddHours(-i)))]);
                rail.OpenSessionKey = "server:s8";
                var group = rail.Groups.Single(g => g.IsWorkItem);
                RailSessionViewModel Open() => group.Sessions.Single(s => s.Id == "s8");

                rail.OpenWorkItemId = "WI-1";
                await Assert.That(group.IsSelected).IsTrue();
                await Assert.That(Open().IsSelected).IsFalse();

                rail.OpenWorkItemId = null;
                await Assert.That(group.IsSelected).IsFalse();
                await Assert.That(Open().IsSelected).IsTrue();
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Repository_groups_hold_their_place_when_a_session_in_one_gets_newer() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);

            static AgentRow Repo(string id, string slug, DateTime created, DateTime? updated = null) =>
                AgentRow.FromLocal(Dto(id, $"/src/{slug}", created: created),
                    new RepoIdentity($"repo:{slug}", slug)) with { LastActivityAt = updated };

            directory.Rows.AddOrUpdate([
                Repo("a1", "acme/alpha", Noon.AddHours(-1), Noon),
                Repo("z1", "acme/zeta", Noon.AddHours(-2), Noon.AddHours(-1)),
            ]);
            await Assert.That(Labels(rail)).IsEquivalentTo(["acme/alpha", "acme/zeta"], CollectionOrdering.Matching);

            directory.Rows.AddOrUpdate(Repo("z1", "acme/zeta", Noon.AddHours(-2), Noon.AddMinutes(5)));
            await Assert.That(Labels(rail)).IsEquivalentTo(["acme/alpha", "acme/zeta"], CollectionOrdering.Matching)
                .Because("activity in one repository must not move its group");

            rail.Sort = RailSort.Created;
            directory.Rows.AddOrUpdate(Repo("z2", "acme/zeta", Noon.AddMinutes(10)));
            await Assert.That(Labels(rail)).IsEquivalentTo(["acme/alpha", "acme/zeta"], CollectionOrdering.Matching)
                .Because("a new session in one repository must not move its group");
            await Assert.That(rail.Groups[1].Sessions.Select(s => s.Id)).IsEquivalentTo(["z2", "z1"], CollectionOrdering.Matching)
                .Because("the sort still orders the sessions inside each group");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Repository_grouping_places_repositories_before_folders_before_no_repository_by_name_whatever_the_sort() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var pending = new BehaviorSubject<IReadOnlySet<string>>(FrozenSet<string>.Empty);
            using var directory = new FakeAgentDirectory();
            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(Noon));
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, time, agentsWithPending: pending);

            AgentRow Repo(string id, string slug, DateTime created, DateTime? updated = null) =>
                AgentRow.FromLocal(Dto(id, $"/src/{slug}", created: created),
                    new RepoIdentity($"repo:{slug.ToLowerInvariant()}", slug)) with { LastActivityAt = updated };
            AgentRow Folder(string id, string path, string leaf, DateTime created, DateTime? updated = null) =>
                AgentRow.FromLocal(Dto(id, path, created: created),
                    new RepoIdentity($"path:{path}", leaf)) with { LastActivityAt = updated };

            directory.Rows.AddOrUpdate([
                // Newer folder than some repos: must still sit in the Folders section below all Repositories.
                Folder("f-perf", "/tmp/kcap-performance", "kcap-performance", Noon.AddDays(-5), Noon.AddMinutes(-1)),
                Folder("f-user", "/Users/norton", "nortonandreev", Noon.AddDays(-1), Noon.AddDays(-10)),
                Repo("r-web", "kurrent-io/kcap-web", Noon.AddDays(-2), Noon.AddDays(-20)),
                Repo("r-cli", "kurrent-io/kcap", Noon.AddDays(-14), Noon.AddMinutes(-5)),
                Repo("r-srv", "acme/alpha-server", Noon.AddDays(-30), Noon.AddDays(-12)),
                AgentRow.FromLocal(Dto("none", null, created: Noon), RepoIdentity.NoRepository),
            ]);

            string[] byName = ["acme/alpha-server", "kurrent-io/kcap", "kurrent-io/kcap-web", "kcap-performance", "nortonandreev", "No repository"];
            await Assert.That(Labels(rail)).IsEquivalentTo(byName, CollectionOrdering.Matching);
            await Assert.That(rail.Groups.Select(g => g.IsSectionStart)).IsEquivalentTo(
                [false, false, false, true, false, true],
                CollectionOrdering.Matching);
            // Folders gets a titled rule above its first group; No repository's header is its rule.
            await Assert.That(rail.Groups.Select(g => g.SectionTitle)).IsEquivalentTo(
                ["", "", "", "Folders", "", ""],
                CollectionOrdering.Matching);
            await Assert.That(rail.Groups.Select(g => g.ShowsSectionDivider)).IsEquivalentTo(
                [false, false, false, true, false, false],
                CollectionOrdering.Matching);
            await Assert.That(rail.Groups.Select(g => g.TitlesSection)).IsEquivalentTo(
                [false, false, false, false, false, true],
                CollectionOrdering.Matching);

            // The timestamps above disagree with name order, so a sort that ranked groups would show here.
            foreach (var sort in Enum.GetValues<RailSort>())
            foreach (var descending in new[] { true, false }) {
                rail.Sort = sort;
                rail.Descending = descending;
                pending.OnNext(new HashSet<string>(StringComparer.Ordinal) { "r-web", "f-user" });
                await Assert.That(Labels(rail)).IsEquivalentTo(byName, CollectionOrdering.Matching)
                    .Because($"{sort} {(descending ? "descending" : "ascending")} orders rows, not groups");
                pending.OnNext(FrozenSet<string>.Empty);
            }

            // Date grouping clears repository section dividers and follows chronological direction under Updated/Created.
            rail.Sort = RailSort.LastUpdated;
            rail.Descending = true;
            rail.Grouping = RailGrouping.Date;
            await Assert.That(rail.Groups.Any(g => g.IsSectionStart)).IsFalse();
            var descDays = Labels(rail).ToArray();
            rail.Descending = false;
            await Assert.That(Labels(rail)).IsEquivalentTo(descDays.Reverse(), CollectionOrdering.Matching);
        });
    }
}
