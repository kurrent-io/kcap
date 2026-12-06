using System.Collections.Frozen;
using System.Globalization;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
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
            directory, open ?? (_ => { }), openRemote ?? (_ => { }), TimeProvider.System);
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
            using var rail = new SessionRailViewModel(directory, opened.Add, _ => { }, TimeProvider.System, pullRequests: prs);
            var row = AgentRow.FromLocal(Dto("a", "/repo") with { SessionId = null }, new RepoIdentity("path:/repo", "repo"));
            directory.Rows.AddOrUpdate(row);
            var session = rail.Groups.Single().Sessions.Single();
            var command = session.OpenCommand;
            rail.SelectedSessionKey = "local:a";
            directory.Rows.AddOrUpdate(row with { Title = "Updated", Model = "new model", SessionId = "published", LiveSubagents = 2, AwaitingInput = false });
            await Assert.That(ReferenceEquals(session, rail.Groups.Single().Sessions.Single())).IsTrue();
            await Assert.That(ReferenceEquals(command, session.OpenCommand)).IsTrue();
            await Assert.That(session.Primary).IsEqualTo("Updated");
            await Assert.That(session.Model).IsEqualTo("new model");
            await Assert.That(session.Meta).EndsWith("2 subagents");
            await Assert.That(session.Status.Kind).IsEqualTo(AgentStatusKind.Working);
            await Assert.That(session.IsSelected).IsTrue();
            await Assert.That(session.PullRequestLabel).IsEqualTo("PR #42");
            await session.OpenCommand.Execute();
            await Assert.That(opened).IsEquivalentTo(["a"]);
            directory.Rows.RemoveKey(row.Key);
            prs.OnNext(new Dictionary<string, RailPullRequestSummary>());
            await Assert.That(session.PullRequestLabel).IsEqualTo("PR #42");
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

            rail.SelectedSessionKey = "local:same";
            await Assert.That(rail.Groups.SelectMany(repo => repo.Sessions).Single(row => row.IsSelected).Key).IsEqualTo("pending:same");

            directory.Rows.Edit(rows => {
                rows.RemoveKey(pending.Key);
                rows.AddOrUpdate(AgentRow.FromLocal(Dto("same", "/repo"), identity));
            });
            await Assert.That(rail.Groups.SelectMany(repo => repo.Sessions).Single(row => row.IsSelected).Key).IsEqualTo("local:same");

            rail.SelectedSessionKey = "remote:same";
            await Assert.That(rail.Groups.SelectMany(repo => repo.Sessions).Single(row => row.IsSelected).Key).IsEqualTo("remote:same");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_collapsed_group_shows_a_local_rows_wake_up_only_while_the_daemon_reports_the_apps_server() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 13, 55, 0, TimeSpan.Zero));
            time.SetLocalTimeZone(TimeZoneInfo.Utc);
            using var directory = new FakeAgentDirectory();
            directory.LocalOnAppServer.OnNext(false);
            using var wakeUps = new BehaviorSubject<IReadOnlyDictionary<string, SessionWakeUps>>(new Dictionary<string, SessionWakeUps> {
                ["s1"] = new([new PendingWakeUp(Guid.NewGuid(), time.GetUtcNow() + TimeSpan.FromMinutes(5), "Read CI", Claimed: false)], time.GetUtcNow()),
            });
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, time, wakeUps: wakeUps);
            directory.Rows.AddOrUpdate(AgentRow.FromLocal(Dto("a", "/a") with { SessionId = "s1" }, new RepoIdentity("path:/a", "a")) with { AwaitingInput = true });
            var group = rail.Groups.Single();
            await group.ToggleCommand.Execute();

            await Assert.That(group.HeaderStatus!.Tip).DoesNotContain("Wake-up");
            directory.LocalOnAppServer.OnNext(true);
            await Assert.That(group.HeaderStatus!.Tip).Contains("Wake-up at 14:00");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Unrelated_pending_changes_leave_other_repository_and_session_presentations_untouched() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var pending = new BehaviorSubject<IReadOnlySet<string>>(new HashSet<string>());
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System, pending);
            directory.Rows.AddOrUpdate(AgentRow.FromLocal(Dto("a", "/a"), new RepoIdentity("path:/a", "a")));
            directory.Rows.AddOrUpdate(AgentRow.FromLocal(Dto("b", "/b"), new RepoIdentity("path:/b", "b")));
            foreach (var repo in rail.Groups) await repo.ToggleCommand.Execute();
            var unaffected = rail.Groups.Single(repo => repo.Label == "b");
            var header = unaffected.HeaderStatus;
            var status = unaffected.Sessions.Single().Status;
            pending.OnNext(new HashSet<string> { "a" });
            await Assert.That(ReferenceEquals(header, unaffected.HeaderStatus)).IsTrue();
            await Assert.That(ReferenceEquals(status, unaffected.Sessions.Single().Status)).IsTrue();
            await Assert.That(rail.Groups.Single(repo => repo.Label == "a").HeaderStatus!.Kind).IsEqualTo(AgentStatusKind.NeedsYou);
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
            await Assert.That(session.Meta).IsEqualTo("<1m ago");
            time.Advance(TimeSpan.FromMinutes(2));
            await Assert.That(session.Meta).IsEqualTo("2m ago");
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
            using var rail = new SessionRailViewModel(directory, opened.Add, _ => { }, TimeProvider.System);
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
            rail.SelectedSessionKey = "local:a-old";
            await rail.OpenNextSessionCommand.Execute();
            rail.SelectedSessionKey = "local:c-only";
            await rail.OpenPreviousSessionCommand.Execute();
            await Assert.That(opened).IsEquivalentTo(["c-only", "a-old"], CollectionOrdering.Matching);

            opened.Clear();
            await Assert.That(rail.OpenAdjacent(1)).IsFalse();
            rail.SelectedSessionKey = "local:b-only";
            await Assert.That(rail.OpenAdjacent(-1)).IsTrue();
            rail.SelectedSessionKey = "local:a-new";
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
    public async Task Counts_track_the_cache() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (service, _, rail) = Build();
            using (rail) {
                await Assert.That(rail.IsEmpty).IsTrue();
                service.Agents.AddOrUpdate(Dto("a1", "/dev/alpha"));
                service.Agents.AddOrUpdate(Dto("a2", "/dev/alpha/wt/feature-x"));
                await Assert.That(rail.IsEmpty).IsFalse();
                await Assert.That(rail.Groups[0].CountText).IsEqualTo("2 live");

                service.Agents.RemoveKey("a2");
                await Assert.That(rail.Groups[0].CountText).IsEqualTo("1 live");
            }
        });
    }

    /// A stopped agent's row reads Done before the server lists its session ended; the group count
    /// agrees with the row instead of calling it live, and the header counts only what runs.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_completed_local_row_counts_as_ended() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
            var repo = new RepoIdentity("path:/repo", "repo");
            directory.Rows.AddOrUpdate(AgentRow.FromLocal(Dto("a", "/repo"), repo));
            directory.Rows.AddOrUpdate(AgentRow.FromLocal(Dto("b", "/repo", status: "Completed"), repo));

            var group = rail.Groups.Single();
            await Assert.That(group.CountText).IsEqualTo("1 live");
            await Assert.That(group.Tooltip).Contains("1 live · 1 ended");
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
                rail.SelectedSessionKey = "local:a1";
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
                rail.SelectedSessionKey = "local:a2";
                await Assert.That(alpha.IsExpanded).IsFalse();
                await Assert.That(alpha.CountText).IsEqualTo("2 live");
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
                rail.SelectedSessionKey = "server:s1";
                rail.Dispose();
                rail.SelectedSessionKey = null;
                rail.SelectedSessionKey = "local:a1";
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
            SessionId = id, Status = status, AccessLevel = "full", Vendor = "claude", Title = title ?? id,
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

            rail.SelectedSessionKey = ended.Key;
            await Assert.That(current(ended)).IsTrue();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Selecting_a_server_row_keeps_its_session_in_the_listing() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, _, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                rail.SelectedSessionKey = "server:s1";
                await Assert.That(sessions.Kept).IsEqualTo("s1");
                rail.SelectedSessionKey = "local:a1";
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

    /// The chip reads Working for a subagent the daemon has lost to a pause, so the group must say
    /// Running too, and the row goes back once the subagent ends.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Status_grouping_follows_work_only_the_transcript_sees() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var sessions = new FakeServerSessionsService();
            var work = new BehaviorSubject<IReadOnlyDictionary<string, RunningWork>>(FrozenDictionary<string, RunningWork>.Empty);
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { },
                new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(Noon)),
                agentsRunningWork: work, openServerSession: _ => { }, sessions: sessions);
            directory.Rows.AddOrUpdate(Local("paused", awaiting: true));
            rail.Grouping = RailGrouping.Status;
            await Assert.That(Labels(rail)).IsEquivalentTo(["Waiting on you"], CollectionOrdering.Matching);

            work.OnNext(new Dictionary<string, RunningWork> { ["local:paused"] = new(0, 1) });
            await Assert.That(Labels(rail)).IsEquivalentTo(["Running"], CollectionOrdering.Matching);

            work.OnNext(FrozenDictionary<string, RunningWork>.Empty);
            await Assert.That(Labels(rail)).IsEquivalentTo(["Waiting on you"], CollectionOrdering.Matching);
        });
    }

    /// The chip reads Working for a parent waiting on input with a subagent still running, so the
    /// group must say Running too.
    [Test]
    public async Task Status_grouping_puts_a_waiting_parent_with_a_live_subagent_under_running() {
        var row = Local("parent", awaiting: true) with { LiveSubagents = 1 };

        await Assert.That(SessionStatusDots.Label(row)).IsEqualTo("Working");
        await Assert.That(SessionRailViewModel.GroupKey(row, RailGrouping.Status, TimeZoneInfo.Utc))
            .IsEqualTo("status:1");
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

                await Assert.That(rail.SortLabel).IsEqualTo("Needs you");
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
                rail.SelectedSessionKey = "server:e1";
                await Assert.That(Ids(rail.Groups.Single()).OrderBy(id => id, StringComparer.Ordinal)).IsEquivalentTo(["a1", "e1"], CollectionOrdering.Matching);

                rail.State = RailState.Ended;
                await Assert.That(Ids(rail.Groups.Single()).OrderBy(id => id, StringComparer.Ordinal)).IsEquivalentTo(["e1", "e2"], CollectionOrdering.Matching);
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Show_more_loads_ended_sessions_and_the_footer_names_what_is_counted() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, _, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                sessions.PagingSubject.OnNext(new ServerSessionsPaging(12, 212, 1, true, false));
                await Assert.That(rail.LoadedText).IsEqualTo("12 of 212 ended sessions");
                await Assert.That(rail.ShowsShowMore).IsTrue();
                await Assert.That(rail.ShowMoreLabel).IsEqualTo("Load 20 more");
                await Assert.That(rail.AtCap).IsFalse();

                var gate = new TaskCompletionSource();
                sessions.ShowMoreGate = gate.Task;
                var loading = rail.ShowMoreCommand.Execute().ToTask();
                await Assert.That(rail.ShowMoreLabel).IsEqualTo("Loading…");
                await Assert.That(await rail.ShowMoreCommand.CanExecute.FirstAsync()).IsFalse();
                gate.SetResult();
                await loading;
                await Assert.That(sessions.ShowMoreCalls).IsEqualTo(1);

                sessions.PagingSubject.OnNext(new ServerSessionsPaging(204, 212, 11, true, false));
                await Assert.That(rail.ShowMoreLabel).IsEqualTo("Load 8 more");

                sessions.PagingSubject.OnNext(new ServerSessionsPaging(500, 1000, 25, false, true));
                await Assert.That(rail.ShowsShowMore).IsFalse();
                await Assert.That(rail.AtCap).IsTrue();
                await Assert.That(SessionRailViewModel.CapNote).IsEqualTo("Loading limit reached · search or narrow the scope for older sessions");
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Completed_ended_listing_hides_the_count_and_pagination() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, _, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                sessions.PagingSubject.OnNext(new ServerSessionsPaging(4, 4, 1, false, false));
                await Assert.That(rail.LoadedText).IsEqualTo("");
                await Assert.That(rail.ShowsShowMore).IsFalse();
                await Assert.That(rail.AtCap).IsFalse();

                sessions.PagingSubject.OnNext(new ServerSessionsPaging(500, 500, 25, false, true));
                await Assert.That(rail.LoadedText).IsEqualTo("");
                await Assert.That(rail.AtCap).IsFalse();
            }
        });
    }

    /// A group with nothing running shows no header count; its tooltip's ended count says it covers
    /// only what is loaded until every page of the ended list is in.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_ended_only_group_counts_in_its_tooltip_what_is_loaded_while_ended_pages_remain() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, _, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                directory.Rows.AddOrUpdate([Server("e1"), Server("e2"), Server("e3"), Server("e4")]);
                sessions.PagingSubject.OnNext(new ServerSessionsPaging(20, 106, 1, true, false));
                var group = rail.Groups.Single();
                await Assert.That(group.CountText).IsEqualTo("");
                await Assert.That(group.Tooltip).Contains("4 ended loaded");

                rail.State = RailState.Live;
                rail.State = RailState.Ended;
                await Assert.That(rail.Groups.Single().Tooltip).Contains("4 ended loaded");

                sessions.PagingSubject.OnNext(new ServerSessionsPaging(106, 106, 6, false, false));
                group = rail.Groups.Single();
                await Assert.That(group.CountText).IsEqualTo("");
                await Assert.That(group.Tooltip).Contains("4 ended");
                await Assert.That(group.Tooltip).DoesNotContain("loaded");
            }
        });
    }

    /// A group with only live rows loaded can still have ended sessions on a later page; the live
    /// count in the header is complete either way.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_live_only_group_counts_its_live_sessions_while_ended_pages_remain() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, _, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                directory.Rows.AddOrUpdate([Local("a"), Local("b")]);
                sessions.PagingSubject.OnNext(new ServerSessionsPaging(20, 106, 1, true, false));
                var group = rail.Groups.Single();
                await Assert.That(group.CountText).IsEqualTo("2 live");
                await Assert.That(group.Tooltip).DoesNotContain("ended");

                rail.State = RailState.Live;
                await Assert.That(rail.Groups.Single().CountText).IsEqualTo("2 live");
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Live_filter_hides_ended_pagination_and_switching_back_restores_it() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, _, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                sessions.PagingSubject.OnNext(new ServerSessionsPaging(20, 84, 1, true, false));
                rail.State = RailState.Live;
                await Assert.That(rail.LoadedText).IsEqualTo("");
                await Assert.That(rail.ShowsShowMore).IsFalse();
                await Assert.That(await rail.ShowMoreCommand.CanExecute.FirstAsync()).IsFalse();

                rail.State = RailState.Ended;
                await Assert.That(rail.LoadedText).IsEqualTo("20 of 84 ended sessions");
                await Assert.That(rail.ShowsShowMore).IsTrue();
                await Assert.That(await rail.ShowMoreCommand.CanExecute.FirstAsync()).IsTrue();

                sessions.PagingSubject.OnNext(new ServerSessionsPaging(500, 1000, 25, false, true));
                rail.State = RailState.Live;
                await Assert.That(rail.LoadedText).IsEqualTo("");
                await Assert.That(rail.AtCap).IsFalse();

                rail.State = RailState.All;
                await Assert.That(rail.LoadedText).IsEqualTo("500 of 1000 ended sessions");
                await Assert.That(rail.AtCap).IsTrue();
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

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Simplified_rail_projections_split_repo_headers_quiet_done_rows_and_reset_in_one_save() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (directory, sessions, _, persisted, rail) = BuildWithControls();
            using (directory) using (sessions) using (rail) {
                directory.Rows.AddOrUpdate(Server("done1", title: "Finished work", lastActivity: Noon.AddHours(-5)));
                directory.Rows.AddOrUpdate(Local("live1", awaiting: false));

                var group = rail.Groups.Single();
                await Assert.That(group.OwnerPrefix).IsEqualTo("kurrent-io/");
                await Assert.That(group.PrimaryLabel).IsEqualTo("kcap-cli");

                var doneRow = group.Sessions.Single(r => r.Id == "done1");
                var liveRow = group.Sessions.Single(r => r.Id == "live1");
                await Assert.That(doneRow.ShowsActiveStatus).IsFalse();
                await Assert.That(doneRow.HasSimplifiedSubline).IsFalse();
                await Assert.That(doneRow.CompactAge).IsEqualTo("5h");
                await Assert.That(liveRow.ShowsActiveStatus).IsTrue();
                await Assert.That(liveRow.HasSimplifiedSubline).IsTrue();

                rail.Scope = RailScope.Team;
                rail.State = RailState.Live;
                rail.Sort = RailSort.Created;
                await Assert.That(rail.HasNarrowingFilters).IsTrue();
                persisted.Clear();

                await rail.ResetFiltersCommand.Execute();
                await Assert.That(rail.FiltersDiffer).IsFalse();
                await Assert.That(rail.HasNarrowingFilters).IsFalse();
                await Assert.That(persisted.Count).IsEqualTo(1);

                // Qualified host/owner/repo labels keep the repo leaf as PrimaryLabel and host/owner/ as OwnerPrefix.
                directory.Rows.AddOrUpdate(AgentRow.FromLocal(
                    Dto("q1", "/src/a") with { Status = "Running" },
                    new RepoIdentity("repo:ghe.corp/acme/kcap-cli", "ghe.corp/acme/kcap-cli")));
                var qualified = rail.Groups.Single(g => g.Key == "repo:ghe.corp/acme/kcap-cli");
                await Assert.That(qualified.OwnerPrefix).IsEqualTo("ghe.corp/acme/");
                await Assert.That(qualified.PrimaryLabel).IsEqualTo("kcap-cli");

                rail.Grouping = RailGrouping.Date;
                await Assert.That(rail.Groups.All(g => g is { IsDateGroup: true, HasOwnerPrefix: false })).IsTrue();
            }

            using var lockedDir = new FakeAgentDirectory();
            using var lockedRail = new SessionRailViewModel(lockedDir, _ => { }, _ => { }, TimeProvider.System, scopeLocked: true);
            lockedRail.State = RailState.Ended;
            await lockedRail.ResetFiltersCommand.Execute();
            await Assert.That(lockedRail.Scope).IsEqualTo(RailScope.Mine);
            await Assert.That(lockedRail.State).IsEqualTo(RailState.All);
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

    [Test]
    [Arguments(20, 20, 0, "Loaded 20 more ended sessions", "")]
    [Arguments(1, 1, 0, "Loaded 1 more ended session", "")]
    [Arguments(20, 20, 1, "Loaded 20 more ended sessions", "8 in collapsed group T")]
    [Arguments(20, 20, 2, "Loaded 20 more ended sessions", "11 in collapsed groups T, kcap")]
    [Arguments(20, 20, 4, "Loaded 20 more ended sessions", "15 in collapsed groups T, kcap and 2 more")]
    [Arguments(20, 17, 0, "Loaded 20 more ended sessions", "3 hidden by filters")]
    [Arguments(20, 0, 2, "Loaded 20 more ended sessions", "11 in collapsed groups T, kcap · 20 hidden by filters")]
    [Arguments(0, 0, 0, "No more ended sessions to load", "")]
    public async Task Load_more_confirms_how_many_sessions_arrived_and_where_they_are_out_of_sight(
            int arrived, int shown, int folded, string title, string subtitle) {
        (string, int)[] groups = [("T", 8), ("kcap", 3), ("server", 2), ("docs", 2)];
        var notice = SessionRailViewModel.LoadMoreNotice(arrived, shown, groups[..folded], failed: false);
        await Assert.That(notice).IsEqualTo(new AppNotice(subtitle, AppNoticeKind.Success, title));
    }

    [Test]
    public async Task Load_more_warns_when_the_page_could_not_be_read() {
        var notice = SessionRailViewModel.LoadMoreNotice(0, 0, [], failed: true);
        await Assert.That(notice).IsEqualTo(new AppNotice("Try again in a moment.", AppNoticeKind.Warning, "Couldn't load more ended sessions"));
    }

    [Test]
    public async Task Load_more_names_what_arrived_when_only_part_of_the_read_failed() {
        var notice = SessionRailViewModel.LoadMoreNotice(2, 2, [("T", 2)], failed: true);
        await Assert.That(notice).IsEqualTo(new AppNotice(
            "Loaded 2 more ended sessions · 2 in collapsed group T · Try again in a moment.", AppNoticeKind.Warning,
            "Couldn't load all the ended sessions"));
    }
}
