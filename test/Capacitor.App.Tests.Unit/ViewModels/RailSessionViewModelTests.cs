using TUnit.Assertions.Enums;
using System.Collections.Frozen;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.Tests.Unit.Services;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.PullRequests;
using Capacitor.Remote.Models;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// RailSessionViewModel's OpenCommand and IsSelected OAPH both run through
/// RxSchedulers.MainThreadScheduler, which is not immediate in a bare test process — see
/// MainWindowViewModelTests' header comment. Every test here runs inside
/// AvaloniaSession.WithImmediateRxScheduler and carries [NotInParallel("AvaloniaSession")].
public class RailSessionViewModelTests {
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel("AvaloniaSession")]
    public async Task Multiple_prs_open_only_the_selected_current_choice(bool remote) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var items = new[] { new RailPullRequestMenuItem(PullRequestWire.Subject(FakePullRequestSource.Link(1)), "First", "Open"),
                new RailPullRequestMenuItem(PullRequestWire.Subject(FakePullRequestSource.Link(2)), "Second", "Draft") };
            using var summaries = new BehaviorSubject<IReadOnlyDictionary<string, RailPullRequestSummary>>(
                new Dictionary<string, RailPullRequestSummary> { ["s1"] = new(items) });
            var opened = new List<(string, AgentOrigin, PullRequestSubjectDto?)>();
            using var row = new RailSessionViewModel((remote ? RemoteRow("a1") : Row()) with { SessionId = "s1" },
                new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System,
                pullRequests: summaries, openPullRequest: (id, origin, subject) => opened.Add((id, origin, subject)));
            row.OpenPullRequestCommand.Execute().Subscribe();
            await Assert.That(opened).IsEmpty();
            row.OpenPullRequestChoiceCommand.Execute(items[0]).Subscribe();
            await Assert.That(opened).IsEquivalentTo(new[] { ("a1", remote ? AgentOrigin.Remote : AgentOrigin.Local, (PullRequestSubjectDto?)items[0].Subject) });
            summaries.OnNext(new Dictionary<string, RailPullRequestSummary>());
            row.OpenPullRequestChoiceCommand.Execute(items[1]).Subscribe();
            await Assert.That(opened).Count().IsEqualTo(1);
        });
    }

    /// Each PR is named in full, since a chip shows only its number and an icon.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Each_pr_is_named_with_its_state_title_and_session() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var row = new RailSessionViewModel(Row() with { SessionId = "s1" },
                new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System,
                pullRequests: new BehaviorSubject<IReadOnlyDictionary<string, RailPullRequestSummary>>(new Dictionary<string, RailPullRequestSummary> {
                    ["s1"] = new([.. Enumerable.Range(1, 5).Select(n => new RailPullRequestMenuItem(PullRequestWire.Subject(FakePullRequestSource.Link(n)), "Retry the upload", "Merged"))]),
                }));
            var item = row.PullRequest!.MenuItems[0];

            await Assert.That(row.PullRequestChipName(item)).IsEqualTo("Open PR #5, Merged: Retry the upload, for Fix the flaky test");
            await Assert.That(row.PullRequestChipName(item with { Title = null })).IsEqualTo("Open PR #5, Merged, for Fix the flaky test");
            await Assert.That(row.AllPullRequestsName).IsEqualTo("Show all 5 pull requests for Fix the flaky test");
            await Assert.That(row.PullRequestTip(item).Description).Contains("Merged").And.Contains("Linked session · Fix the flaky test");
            await Assert.That(row.AllPullRequestsTip!.Description).Contains("5 pull requests").And.Contains("Linked session · Fix the flaky test");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Two_prs_with_one_number_open_their_own_repository() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var opened = new List<PullRequestSubjectDto?>();
            using var row = new RailSessionViewModel(Row() with { SessionId = "s1" },
                new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System,
                pullRequests: new BehaviorSubject<IReadOnlyDictionary<string, RailPullRequestSummary>>(new Dictionary<string, RailPullRequestSummary> {
                    ["s1"] = new([.. new[] { "web", "api" }.Select(repo => new RailPullRequestMenuItem(
                        PullRequestWire.Subject(FakePullRequestSource.Link(5) with { RepoName = repo }), null, "Open"))]),
                }), openPullRequest: (_, _, subject) => opened.Add(subject));

            foreach (var item in row.PullRequest!.MenuItems) row.OpenPullRequestChoiceCommand.Execute(item).Subscribe();

            await Assert.That(opened.Select(s => s!.RepoName)).IsEquivalentTo(new[] { "api", "web" }, CollectionOrdering.Matching);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Pr_metadata_updates_and_its_action_is_separate_from_session_opening() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var summaries = new BehaviorSubject<IReadOnlyDictionary<string, RailPullRequestSummary>>(
                new Dictionary<string, RailPullRequestSummary>());
            using var localReadable = new BehaviorSubject<bool>(true);
            var openedSessions = new List<string>();
            var openedPrs = new List<(string, AgentOrigin, PullRequestSubjectDto?)>();
            using var row = new RailSessionViewModel(Row() with { SessionId = "s1" },
                new BehaviorSubject<string?>(null), NoPending, NotStale, openedSessions.Add, _ => { }, TimeProvider.System,
                pullRequests: summaries, localOnAppServer: localReadable,
                openPullRequest: (id, origin, subject) => openedPrs.Add((id, origin, subject)));
            var changes = new List<string?>();
            row.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
            await Assert.That(row.HasPullRequest).IsFalse();
            summaries.OnNext(new Dictionary<string, RailPullRequestSummary> {
                ["s1"] = new([new(PullRequestWire.Subject(FakePullRequestSource.Link(142)), null, "Draft")]),
            });
            await Assert.That(row.PullRequestLabel).IsEqualTo("PR #142");
            await Assert.That(row.PullRequestStatus!.Text).IsEqualTo("Draft");
            await Assert.That(row.LinkedPullRequestTip!.Description).Contains("Linked session · Fix the flaky test");
            await Assert.That(row.Primary).IsEqualTo("Fix the flaky test");
            await Assert.That(changes).Contains(nameof(RailSessionViewModel.PullRequestLabel));
            row.OpenPullRequestCommand.Execute().Subscribe();
            await Assert.That(openedPrs).IsEquivalentTo(new[] { ("a1", AgentOrigin.Local, row.PullRequest!.Subject) });
            await Assert.That(openedSessions).IsEmpty();
            summaries.OnNext(new Dictionary<string, RailPullRequestSummary> { ["s1"] = new([
                    new(PullRequestWire.Subject(FakePullRequestSource.Link(1)), null, "Open"),
                    new(PullRequestWire.Subject(FakePullRequestSource.Link(2)), null, "Open"),
                    new(PullRequestWire.Subject(FakePullRequestSource.Link(3)), null, "Open"),
                ]) });
            await Assert.That(row.PullRequestLabel).IsEqualTo("3 PRs");
            await Assert.That(row.HasPullRequestLifecycle).IsFalse();
            localReadable.OnNext(false);
            await Assert.That(row.HasPullRequest).IsFalse();
            row.OpenPullRequestCommand.Execute().Subscribe();
            await Assert.That(openedPrs).Count().IsEqualTo(1);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_remote_pr_opens_on_the_remote_origin_even_when_local_reads_are_disabled() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            AgentOrigin? opened = null;
            PullRequestSubjectDto? openedSubject = null;
            using var row = new RailSessionViewModel(RemoteRow("a1") with { SessionId = "s1" },
                new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System,
                pullRequests: new BehaviorSubject<IReadOnlyDictionary<string, RailPullRequestSummary>>(
                    new Dictionary<string, RailPullRequestSummary> { ["s1"] = new([new(PullRequestWire.Subject(FakePullRequestSource.Link(142)), null, "Unknown")]) }),
                localOnAppServer: new BehaviorSubject<bool>(false), openPullRequest: (_, origin, subject) => { opened = origin; openedSubject = subject; });
            row.OpenPullRequestCommand.Execute().Subscribe();
            await Assert.That(opened).IsEqualTo(AgentOrigin.Remote);
            await Assert.That(openedSubject).IsEqualTo(row.PullRequest!.Subject);
        });
    }

    sealed class RecordingRowActions : IRailSessionActions {
        public readonly List<string> Calls = [];
        public void Rename(AgentRow row) => Calls.Add($"rename {row.Id}");
        public Task MakePrivateAsync(AgentRow row, string label) { Calls.Add($"private {label}"); return Task.CompletedTask; }
        public Task DeleteAsync(AgentRow row, string label) { Calls.Add($"delete {label}"); return Task.CompletedTask; }
        public void Terminate(AgentRow row, string label) => Calls.Add($"terminate {label}");
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_row_without_actions_offers_no_menu() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var row = new RailSessionViewModel(Row() with { SessionId = "s1" },
                new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            await Assert.That(row.HasMenu).IsFalse();
            await Assert.That(((System.Windows.Input.ICommand)row.RenameCommand).CanExecute(null)).IsFalse();
            await Assert.That(((System.Windows.Input.ICommand)row.TerminateCommand).CanExecute(null)).IsFalse();
        });
    }

    /// The items follow the row as the directory revises it: a session id arriving enables the session items, and
    /// the agent ending disables Terminate.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Menu_items_follow_the_row_and_run_against_its_latest_state() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var actions = new RecordingRowActions();
            using var row = new RailSessionViewModel(Row() with { SessionId = null },
                new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System,
                sessionActions: actions);
            static bool Can(System.Windows.Input.ICommand command) => command.CanExecute(null);
            await Assert.That(row.HasMenu).IsTrue();
            await Assert.That(Can(row.RenameCommand)).IsFalse();
            await Assert.That(Can(row.TerminateCommand)).IsTrue();

            row.Update(Row() with { SessionId = "s1" });
            await Assert.That(Can(row.RenameCommand)).IsTrue();
            await Assert.That(Can(row.MakePrivateCommand)).IsTrue();
            await Assert.That(Can(row.DeleteCommand)).IsTrue();
            await row.RenameCommand.Execute();
            await row.MakePrivateCommand.Execute();
            await row.DeleteCommand.Execute();
            await row.TerminateCommand.Execute();
            await Assert.That(actions.Calls).IsEquivalentTo(new[] {
                "rename a1", "private Fix the flaky test", "delete Fix the flaky test", "terminate Fix the flaky test",
            }, CollectionOrdering.Matching);

            row.Update(Row(status: "Completed") with { SessionId = "s1" });
            await Assert.That(Can(row.TerminateCommand)).IsFalse();
        });
    }

    static FakeTimeProvider WakeClock() {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 13, 55, 0, TimeSpan.Zero));
        time.SetLocalTimeZone(TimeZoneInfo.Utc);
        return time;
    }

    static IReadOnlyDictionary<string, SessionWakeUps> WakeUpAt(FakeTimeProvider time, string sessionId, TimeSpan delay) =>
        new Dictionary<string, SessionWakeUps> {
            [sessionId] = new([new PendingWakeUp(Guid.NewGuid(), time.GetUtcNow() + delay, "Read CI", Claimed: false)], time.GetUtcNow()),
        };

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_pending_wake_up_shows_the_bell_and_the_tooltip_fact() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var time = WakeClock();
            using var wakeUps = new BehaviorSubject<IReadOnlyDictionary<string, SessionWakeUps>>(WakeUpAt(time, "s1", TimeSpan.FromSeconds(270)));
            using var row = new RailSessionViewModel(Row(awaitingInput: true) with { SessionId = "s1" },
                new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, time, wakeUps: wakeUps);

            await Assert.That(row.HasWakeUp).IsTrue();
            await Assert.That(row.WakeUpTip).IsEqualTo("Wake-up at 13:59 (in 4m)");
            await Assert.That(row.Tooltip).Contains("Wake-up at 13:59 (in 4m)");
        });
    }

    /// The bell adds the wake-up; the word still says what the agent is doing now.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_status_word_stays_idle() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var time = WakeClock();
            using var wakeUps = new BehaviorSubject<IReadOnlyDictionary<string, SessionWakeUps>>(WakeUpAt(time, "s1", TimeSpan.FromMinutes(5)));
            using var row = new RailSessionViewModel(Row(awaitingInput: true) with { SessionId = "s1" },
                new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, time, wakeUps: wakeUps);

            await Assert.That(row.Status.Label).IsEqualTo("Idle");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_age_tick_refreshes_the_relative_time() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var time = WakeClock();
            using var ticks = new Subject<System.Reactive.Unit>();
            using var wakeUps = new BehaviorSubject<IReadOnlyDictionary<string, SessionWakeUps>>(WakeUpAt(time, "s1", TimeSpan.FromSeconds(270)));
            using var row = new RailSessionViewModel(Row(awaitingInput: true) with { SessionId = "s1" },
                new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, time, ageTicks: ticks, wakeUps: wakeUps);

            time.Advance(TimeSpan.FromMinutes(1));
            ticks.OnNext(System.Reactive.Unit.Default);

            await Assert.That(row.WakeUpTip).IsEqualTo("Wake-up at 13:59 (in 3m)");
            await Assert.That(row.Status.Tip).Contains("(in 3m)");
        });
    }

    /// A local row's session id names a session on the app's server only while the daemon reports that server.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_local_row_on_another_server_shows_no_wake_up() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var time = WakeClock();
            using var wakeUps = new BehaviorSubject<IReadOnlyDictionary<string, SessionWakeUps>>(WakeUpAt(time, "s1", TimeSpan.FromMinutes(5)));
            using var localReadable = new BehaviorSubject<bool>(false);
            using var local = new RailSessionViewModel(Row(awaitingInput: true) with { SessionId = "s1" },
                new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, time, localOnAppServer: localReadable, wakeUps: wakeUps);
            using var remote = new RailSessionViewModel(RemoteRow("a2") with { SessionId = "s1" },
                new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, time, localOnAppServer: localReadable, wakeUps: wakeUps);

            await Assert.That(local.HasWakeUp).IsFalse();
            await Assert.That(local.Status.Tip).DoesNotContain("Wake-up");
            await Assert.That(remote.HasWakeUp).IsTrue();
            localReadable.OnNext(true);
            await Assert.That(local.HasWakeUp).IsTrue();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task No_wake_up_hides_the_bell() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var time = WakeClock();
            using var wakeUps = new BehaviorSubject<IReadOnlyDictionary<string, SessionWakeUps>>(new Dictionary<string, SessionWakeUps>());
            using var row = new RailSessionViewModel(Row(awaitingInput: true) with { SessionId = "s1" },
                new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, time, wakeUps: wakeUps);
            await Assert.That(row.HasWakeUp).IsFalse();
            await Assert.That(row.WakeUpTip).IsNull();

            wakeUps.OnNext(WakeUpAt(time, "s1", TimeSpan.FromMinutes(5)));
            await Assert.That(row.HasWakeUp).IsTrue();
            wakeUps.OnNext(WakeUpAt(time, "other", TimeSpan.FromMinutes(5)));

            await Assert.That(row.HasWakeUp).IsFalse();
            await Assert.That(row.Status.Tip).DoesNotContain("Wake-up");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_status_tip_labels_a_remote_model_from_its_daemon_catalog_once_it_arrives() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var feeds = new SessionModelFeeds();
            var remote = RemoteRow("a1") with { Vendor = "cursor", Model = "composer-2.5[fast=true]" };
            using var row = new RailSessionViewModel(remote, new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, TimeProvider.System, models: feeds.Catalog);
            await Assert.That(row.Status.Tip).Contains("Model\ncomposer-2.5[fast=true]");

            feeds.Registry.OnNext([SessionModelFeeds.Daemon("work-mac", "u1", "cursor", ("composer-2.5", "Composer 2.5"))]);

            await Assert.That(row.Status.Tip).Contains("Model\nComposer 2.5 (fast=true)");
        });
    }

    static readonly IObservable<IReadOnlySet<string>> NoPending = new BehaviorSubject<IReadOnlySet<string>>(new HashSet<string>());
    static readonly IObservable<bool> NotStale = new BehaviorSubject<bool>(false);
    static readonly RepoIdentity Repo = new("path:/repo", "repo");

    static AgentRow Row(
            string id = "a1", string kind = "agent", string vendor = "claude", string status = "Running",
            string? model = "Opus 5", string? title = "Fix the flaky test", bool? awaitingInput = null, int? liveSubagents = null) =>
        AgentRow.FromLocal(
            new(id, kind, vendor, "/repo", status, null, null, null, DateTime.UtcNow, model, null,
                Title: title, AwaitingInput: awaitingInput, LiveSubagents: liveSubagents),
            Repo);

    static AgentRow LocalRow(string id) => Row(id: id);

    static AgentRow RemoteRow(string id) => AgentRow.FromRemote(new AgentInstanceDto {
        AgentId = id, Status = "Running", DaemonName = "work-mac", OwnerUserId = "u1",
        Vendor = "claude", RepoOwner = "o", RepoName = "r",
    });

    /// An attached agent steers a session in its owner's terminal, whichever lane reports it, so its row says that and
    /// nothing a hosted agent's says: no machine badge, no kind word, no checkout and no daemon's group. A hosted agent
    /// beside it reads as before.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_attached_agent_does_not_read_as_hosted_in_the_rail() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var fromServer = AgentRow.FromRemote(new AgentInstanceDto {
                AgentId = "mod-1", SessionId = "s1", Status = "running", DaemonName = "work-mac", OwnerUserId = "u1",
                Vendor = "claude", Attached = true,
            });
            var fromDaemon = AgentRow.FromLocal(
                new("mod-2", "attached", "claude", null, "Running", null, null, null, DateTime.UtcNow, null, null,
                    HasTerminal: false, SessionId: "s2"),
                RepoIdentity.NoRepository);

            foreach (var attached in new[] { fromServer, fromDaemon }) {
                using var row = new RailSessionViewModel(attached, new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);
                await Assert.That(row.IsAttached).IsTrue();
                await Assert.That(row.MachineBadge).IsNull();
                await Assert.That(row.IsTerminalSession).IsFalse();
                await Assert.That(row.Tooltip).DoesNotContain("daemon");
                await Assert.That(row.Meta).DoesNotContain("attached");
                await Assert.That(row.CheckoutPath).IsNull();
            }
            await Assert.That(fromServer.RepoGroupKey).IsEqualTo("path:");
            await Assert.That(fromServer.RepoGroupLabel).IsEqualTo("No repository");

            using var hosted = new RailSessionViewModel(RemoteRow("a1"), new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            await Assert.That(hosted.IsAttached).IsFalse();
            await Assert.That(hosted.MachineBadge).IsEqualTo("work-mac");
            await Assert.That(hosted.Tooltip).Contains("Machine · remote daemon");
            await Assert.That(RemoteRow("a1").RepoGroupKey).IsEqualTo("repo:o/r");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_pending_row_reads_its_launch_stage_and_opens_locally() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var pending = AgentRow.FromPending(
                new PendingLaunchDto("p1", "claude", "/repo", "Fix the flaky test", DateTime.UtcNow, "session_created"), Repo);
            var opened = new List<string>();
            using var row = new RailSessionViewModel(pending, new BehaviorSubject<string?>(null), NoPending, NotStale, opened.Add, _ => throw new InvalidOperationException("remote"), TimeProvider.System);

            await Assert.That(row.IsStarting).IsTrue();
            await Assert.That(row.Meta).IsEqualTo("Session created");
            await Assert.That(row.Tooltip).Contains("Starting");
            await Assert.That(row.Primary).IsEqualTo("Fix the flaky test");
            row.OpenCommand.Execute().Subscribe();
            await Assert.That(opened).IsEquivalentTo(new[] { "p1" });
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_published_row_is_not_starting() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var row = new RailSessionViewModel(Row(status: "Starting"), new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            await Assert.That(row.IsStarting).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Title_is_primary_and_the_tip_names_the_harness_and_model() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var row = new RailSessionViewModel(Row(), new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            await Assert.That(row.Primary).IsEqualTo("Fix the flaky test");
            await Assert.That(row.HasTitle).IsTrue();
            await Assert.That(row.Vendor).IsEqualTo("claude");
            await Assert.That(row.HasVendor).IsTrue();
            await Assert.That(row.Model).IsEqualTo("Opus 5");
            await Assert.That(row.Tooltip).Contains("Harness\nClaude Code");
            await Assert.That(row.Tooltip).Contains("Model\nOpus 5");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Null_title_leaves_the_chips_line_to_carry_the_row() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var row = new RailSessionViewModel(Row(title: null), new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            await Assert.That(row.HasTitle).IsFalse();
            await Assert.That(row.Vendor).IsEqualTo("claude");
            await Assert.That(row.Model).IsEqualTo("Opus 5");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Non_agent_kind_goes_to_the_meta_line_not_the_vendor_chip() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var row = new RailSessionViewModel(Row(kind: "review", title: null), new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            await Assert.That(row.Vendor).IsEqualTo("claude");
            await Assert.That(row.Meta).StartsWith("review · ");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Borrowed_work_location_marks_the_meta_line_and_the_tooltip_names_the_checkout() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var dto = new AgentStatusDto("a1", "review-flow", "codex", "/repo", "Running", null, null, null, DateTime.UtcNow, "Opus 5", null, Title: "Fix the flaky test") with {
                WorktreePath = "/repo/.capacitor/worktrees/agent-1", WorkLocation = "borrowed",
                BorrowedFrom = "/repo/.capacitor/worktrees/agent-1" };
            using var row = new RailSessionViewModel(AgentRow.FromLocal(dto, Repo), new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            await Assert.That(row.Vendor).IsEqualTo("codex");
            await Assert.That(row.Model).IsEqualTo("Opus 5");
            await Assert.That(row.Meta).StartsWith("review-flow · borrowed · ");
            await Assert.That(row.Tooltip).Contains("/repo/.capacitor/worktrees/agent-1");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Null_model_leaves_the_model_off_the_tip() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var row = new RailSessionViewModel(Row(model: null), new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            await Assert.That(row.Model).IsNull();
            await Assert.That(row.Tooltip).Contains("Harness\nClaude Code");
            await Assert.That(row.Tooltip).DoesNotContain("Model\n");
        });
    }

    /// A finished turn is Idle; a live turn is Working; an unknown turn keeps the daemon's word.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Awaiting_input_is_idle_and_a_live_turn_is_working() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var waiting = new RailSessionViewModel(Row(awaitingInput: true), new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            using var working = new RailSessionViewModel(Row(awaitingInput: false), new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            using var older   = new RailSessionViewModel(Row(awaitingInput: null), new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            await Assert.That(waiting.Status.Kind).IsEqualTo(AgentStatusKind.Idle);
            await Assert.That(waiting.Status.Label).IsEqualTo("Idle");
            await Assert.That(waiting.Status.AccessibleName).IsEqualTo("Idle");
            await Assert.That(waiting.Tooltip).DoesNotContain("Waiting for input");
            await Assert.That(working.Status.Kind).IsEqualTo(AgentStatusKind.Working);
            await Assert.That(working.Status.Label).IsEqualTo("Working");
            await Assert.That(working.Tooltip).DoesNotContain("Waiting for input");
            await Assert.That(older.Status.Kind).IsEqualTo(AgentStatusKind.Other);
            await Assert.That(older.Status.Label).IsEqualTo("Running");
            await Assert.That(older.Status.ShowsRing).IsTrue();
            await Assert.That(older.Status.ShowsSettledMark).IsFalse();
            await Assert.That(older.Status.Pulses).IsFalse();
        });
    }

    /// A flow participant between rounds waits on the flow, not on the user, who cannot message
    /// it anyway.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Awaiting_input_on_a_flow_participant_does_not_set_the_pip() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var row = new RailSessionViewModel(Row(kind: "review-flow", awaitingInput: true), new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            await Assert.That(row.Status.Kind).IsNotEqualTo(AgentStatusKind.Idle);
            await Assert.That(row.Tooltip).DoesNotContain("Waiting for input");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task IsSelected_tracks_the_selection_observable() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var selected = new BehaviorSubject<string?>(null);
            using var row = new RailSessionViewModel(Row(id: "a1"), selected, NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            await Assert.That(row.IsSelected).IsFalse();
            selected.OnNext("local:a1");
            await Assert.That(row.IsSelected).IsTrue();
            selected.OnNext("remote:a1");
            await Assert.That(row.IsSelected).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task OpenCommand_invokes_the_local_callback_with_the_id() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            string? opened = null;
            using var row = new RailSessionViewModel(Row(id: "a9"), new BehaviorSubject<string?>(null), NoPending, NotStale, id => opened = id, _ => { }, TimeProvider.System);
            row.OpenCommand.Execute().Subscribe();
            await Assert.That(opened).IsEqualTo("a9");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task OpenCommand_invokes_the_remote_callback_and_the_row_carries_its_machine_badge() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var dto = new AgentInstanceDto {
                AgentId = "b1", Status = "Running", DaemonName = "work-mac", OwnerUserId = "u1",
                Vendor = "claude", RepoOwner = "o", RepoName = "r",
            };
            string? openedRemote = null;
            string? openedLocal = null;
            using var row = new RailSessionViewModel(
                AgentRow.FromRemote(dto), new BehaviorSubject<string?>(null), NoPending, NotStale, id => openedLocal = id, id => openedRemote = id, TimeProvider.System);
            await Assert.That(row.IsRemote).IsTrue();
            await Assert.That(row.MachineBadge).IsEqualTo("work-mac");
            row.OpenCommand.Execute().Subscribe();
            await Assert.That(openedRemote).IsEqualTo("b1");
            await Assert.That(openedLocal).IsNull();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Needs_you_follows_the_pending_set_and_the_status() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var pending = new BehaviorSubject<IReadOnlySet<string>>(new HashSet<string>());
            using var row = new RailSessionViewModel(Row(status: "Running"), new BehaviorSubject<string?>(null), pending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            await Assert.That(row.Status.Kind).IsEqualTo(AgentStatusKind.Other);
            pending.OnNext(new HashSet<string> { "a1" });
            await Assert.That(row.Status.Kind).IsEqualTo(AgentStatusKind.NeedsYou);
            await Assert.That(row.Tooltip).Contains("Pending response");
            pending.OnNext(new HashSet<string>());
            await Assert.That(row.Status.Kind).IsEqualTo(AgentStatusKind.Other);

            using var failed = new RailSessionViewModel(Row(status: "Failed"), new BehaviorSubject<string?>(null), pending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            await Assert.That(failed.Status.Kind).IsEqualTo(AgentStatusKind.Failed);
            await Assert.That(failed.Status.Label).IsEqualTo("Failed");

            using var idle = new RailSessionViewModel(Row(awaitingInput: true), new BehaviorSubject<string?>(null), pending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            await Assert.That(idle.Status.Kind).IsEqualTo(AgentStatusKind.Idle);
            pending.OnNext(new HashSet<string> { "a1" });
            await Assert.That(idle.Status.Kind).IsEqualTo(AgentStatusKind.NeedsYou);
            pending.OnNext(new HashSet<string>());
            await Assert.That(idle.Status.Kind).IsEqualTo(AgentStatusKind.Idle);

            var asked = new BehaviorSubject<IReadOnlySet<string>>(new HashSet<string> { "a1" });
            using var question = new RailSessionViewModel(
                Row(awaitingInput: true), new BehaviorSubject<string?>(null), pending, NotStale, _ => { }, _ => { },
                TimeProvider.System, asked);
            await Assert.That(question.Status.Kind).IsEqualTo(AgentStatusKind.Answer);
            await Assert.That(question.Status.Label).IsEqualTo("Answer");
            await Assert.That(question.Status.AccessibleName).IsEqualTo("An answer is expected");
            await Assert.That(question.Tooltip).DoesNotContain("Pending response");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_remote_row_says_it_cannot_update_while_the_lane_is_down_and_a_local_row_never_does() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var stale = new BehaviorSubject<bool>(true);
            using var remote = new RailSessionViewModel(RemoteRow("r1"), new BehaviorSubject<string?>(null), NoPending, stale, _ => { }, _ => { }, TimeProvider.System);
            using var local = new RailSessionViewModel(LocalRow("a1"), new BehaviorSubject<string?>(null), NoPending, stale, _ => { }, _ => { }, TimeProvider.System);
            await Assert.That(remote.LaneNote).IsEqualTo(RailSessionViewModel.LaneStaleNote);
            await Assert.That(remote.RowAccessibleName).EndsWith(", " + RailSessionViewModel.LaneStaleNote);
            await Assert.That(KcapTip.Session(remote.Status, remote.Primary, remote.MachineBadge, remote.CheckoutPath, remote.LaneNote).Description)
                .Contains(RailSessionViewModel.LaneStaleNote);
            await Assert.That(local.LaneNote).IsNull();
            await Assert.That(local.RowAccessibleName).IsEqualTo(local.SessionAccessibleName);

            stale.OnNext(false);
            await Assert.That(remote.LaneNote).IsNull();
            await Assert.That(remote.RowAccessibleName).IsEqualTo(remote.SessionAccessibleName);
        });
    }


    /// A background command under a finished turn leaves the row Idle and shows beside it, and goes
    /// once the command ends. The count is keyed by lane: an unproven twin on the other lane is a
    /// different session under the same id.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_running_background_command_shows_beside_an_idle_row() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var commands = new BehaviorSubject<IReadOnlyDictionary<string, RunningWork>>(FrozenDictionary<string, RunningWork>.Empty);
            using var row = new RailSessionViewModel(Row(awaitingInput: true), new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, TimeProvider.System, agentsRunningWork: commands);
            await Assert.That(row.HasRunningCommands).IsFalse();

            commands.OnNext(new Dictionary<string, RunningWork> { ["remote:a1"] = new(2, 0) });
            await Assert.That(row.HasRunningCommands).IsFalse();

            commands.OnNext(new Dictionary<string, RunningWork> { ["local:a1"] = new(2, 0) });
            await Assert.That(row.Status.Kind).IsEqualTo(AgentStatusKind.Idle);
            await Assert.That(row.Status.Pulses).IsFalse();
            await Assert.That(row.HasRunningCommands).IsTrue();
            await Assert.That(row.RunningCommandsTip).IsEqualTo("2 commands running");
            await Assert.That(row.Tooltip).Contains("2 commands running");
            await Assert.That(row.HasRunningSubagents).IsFalse();

            commands.OnNext(FrozenDictionary<string, RunningWork>.Empty);
            await Assert.That(row.HasRunningCommands).IsFalse();
            await Assert.That(row.RunningCommandsTip).IsNull();
        });
    }

    /// A subagent paused on its own background work has left the daemon's count, so the transcript
    /// alone names it; the count stays keyed by lane, and the meta line never repeats it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_subagent_only_the_transcript_sees_shows_beside_an_idle_row() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var work = new BehaviorSubject<IReadOnlyDictionary<string, RunningWork>>(FrozenDictionary<string, RunningWork>.Empty);
            using var row = new RailSessionViewModel(Row(awaitingInput: true, liveSubagents: 0), new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, TimeProvider.System, agentsRunningWork: work);
            await Assert.That(row.HasRunningSubagents).IsFalse();

            work.OnNext(new Dictionary<string, RunningWork> { ["remote:a1"] = new(0, 2) });
            await Assert.That(row.HasRunningSubagents).IsFalse();

            work.OnNext(new Dictionary<string, RunningWork> { ["local:a1"] = new(0, 2) });
            await Assert.That(row.Status.Kind).IsEqualTo(AgentStatusKind.Idle);
            await Assert.That(row.HasRunningSubagents).IsTrue();
            await Assert.That(row.RunningSubagentsTip).IsEqualTo("2 subagents running");
            await Assert.That(row.Tooltip).Contains("2 subagents running");
            await Assert.That(row.Meta).DoesNotContain("subagent");
            await Assert.That(row.CompactSubtleMeta).DoesNotContain("subagent");

            work.OnNext(FrozenDictionary<string, RunningWork>.Empty);
            await Assert.That(row.HasRunningSubagents).IsFalse();
        });
    }

    /// Neither count alone is right: the daemon loses a paused subagent, and the transcript hears of
    /// a new one a read after the daemon does, or never, where its feed cannot be read.
    [Test]
    [Arguments(2, 1, "2 subagents running")]
    [Arguments(1, 2, "2 subagents running")]
    [Arguments(3, 0, "3 subagents running")]
    [Arguments(1, 0, "1 subagent running")]
    [Arguments(0, 0, null)]
    [NotInParallel("AvaloniaSession")]
    public async Task The_row_shows_whichever_count_sees_more(int daemon, int transcript, string? shown) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var work = new BehaviorSubject<IReadOnlyDictionary<string, RunningWork>>(
                new Dictionary<string, RunningWork> { ["local:a1"] = new(1, transcript) });
            using var row = new RailSessionViewModel(Row(awaitingInput: true, liveSubagents: daemon), new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, TimeProvider.System, agentsRunningWork: work);

            await Assert.That(row.RunningSubagentsTip).IsEqualTo(shown);
            await Assert.That(row.HasRunningSubagents).IsEqualTo(shown is not null);
        });
    }

    /// Only a running turn is Working: live subagents under a waiting parent read Idle, with the
    /// count on the tip, until a pending response outranks it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Live_subagents_under_a_waiting_parent_read_idle_until_a_pending_response_outranks_it() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var pending = new BehaviorSubject<IReadOnlySet<string>>(new HashSet<string>());
            using var waiting = new RailSessionViewModel(Row(id: "a1", awaitingInput: true, liveSubagents: 2), new BehaviorSubject<string?>(null), pending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            using var busy    = new RailSessionViewModel(Row(id: "a2", awaitingInput: false, liveSubagents: 2), new BehaviorSubject<string?>(null), pending, NotStale, _ => { }, _ => { }, TimeProvider.System);

            await Assert.That(waiting.Status.Kind).IsEqualTo(AgentStatusKind.Idle);
            await Assert.That(waiting.Status.Pulses).IsFalse();
            await Assert.That(waiting.Tooltip).Contains("2 subagents running");
            await Assert.That(waiting.HasRunningSubagents).IsTrue();
            pending.OnNext(new HashSet<string> { "a1" });
            await Assert.That(waiting.Status.Kind).IsEqualTo(AgentStatusKind.NeedsYou);

            await Assert.That(busy.Status.Kind).IsEqualTo(AgentStatusKind.Working);
            await Assert.That(busy.Status.Pulses).IsTrue();
            await Assert.That(busy.HasRunningSubagents).IsTrue();
        });
    }

    /// The bell sits on the subline beside the status, so a settled row with a wake-up still shows it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_wake_up_opens_the_subline_of_a_settled_row() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var time = WakeClock();
            using var wakeUps = new BehaviorSubject<IReadOnlyDictionary<string, SessionWakeUps>>(new Dictionary<string, SessionWakeUps>());
            using var row = new RailSessionViewModel(Row(status: "Completed") with { SessionId = "s1" },
                new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, time, wakeUps: wakeUps);
            await Assert.That(row.ShowsActiveStatus).IsFalse();
            await Assert.That(row.HasSimplifiedSubline).IsFalse();

            var notified = new List<string?>();
            row.PropertyChanged += (_, e) => notified.Add(e.PropertyName);
            wakeUps.OnNext(WakeUpAt(time, "s1", TimeSpan.FromMinutes(5)));

            await Assert.That(row.HasSimplifiedSubline).IsTrue();
            await Assert.That(notified).Contains(nameof(RailSessionViewModel.HasSimplifiedSubline));
        });
    }

    /// A remote row carries no count, and a pending row pulses for its start.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_remote_row_is_unchanged_and_a_pending_row_still_pulses() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var remote = new RailSessionViewModel(RemoteRow("r1"), new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);
            var pendingRow = AgentRow.FromPending(new PendingLaunchDto("p1", "claude", "/repo", "t", DateTime.UtcNow, "spawned"), Repo);
            using var pending = new RailSessionViewModel(pendingRow, new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, TimeProvider.System);

            await Assert.That(remote.Status.Pulses).IsFalse();
            await Assert.That(remote.Status.Label).IsEqualTo("Running");
            await Assert.That(remote.Meta).DoesNotContain("subagent");
            await Assert.That(remote.Tooltip).DoesNotContain("subagent");
            await Assert.That(pending.Status.Kind).IsEqualTo(AgentStatusKind.Starting);
            await Assert.That(pending.Status.Pulses).IsTrue();
            await Assert.That(pending.Tooltip).Contains("Process started");
        });
    }

    // ── server rows ────────────────────────────────────────────────────────────────────────────

    static readonly DateTime Started = new(2026, 10, 22, 13, 4, 24, DateTimeKind.Utc);
    static readonly DateTime Ended = new(2026, 10, 22, 16, 56, 41, DateTimeKind.Utc);

    static AgentRow ServerRow(string status = "ended", string ownerName = "Tony Young", bool stale = false, string? repoName = "kcap-cli", bool hosted = false) =>
        AgentRow.FromServer(new RepoSessionDto {
            SessionId = "s1", Status = status, Vendor = "claude", Title = "Desktop app RAM growth",
            Owner = new() { UserId = "u2", DisplayName = ownerName, AvatarUrl = "https://avatars.example/u2" },
            StartedAt = new DateTimeOffset(Started), LastActivityAt = new DateTimeOffset(status == "ended" ? Ended : Started),
            EndedAt = status == "ended" ? new DateTimeOffset(Ended) : null, Stale = stale,
            Repo = repoName is null ? null : new() { Hash = "h", Owner = "kurrent-io", Name = repoName },
        }, hostedPresentation: hosted);

    static FakeTimeProvider At(DateTime utc) => new(new DateTimeOffset(utc));

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_ended_server_row_shows_ended_meta_and_an_ended_status() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var row = new RailSessionViewModel(ServerRow(), new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, At(Ended.AddHours(2)));

            await Assert.That(row.IsServer).IsTrue();
            await Assert.That(row.IsEnded).IsTrue();
            await Assert.That(row.IsTerminalSession).IsFalse();
            await Assert.That(row.Meta).IsEqualTo("2h ago · 3h 52m");
            await Assert.That(row.Status.Ended).IsTrue();
            await Assert.That(row.Status.Kind).IsEqualTo(AgentStatusKind.Done);
        });
    }

    /// A stamp that arrives as local time is the same instant as its UTC form, so the age does not
    /// move by the machine's UTC offset.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_local_time_stamp_ages_from_the_same_instant_as_its_utc_form() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var local = ServerRow() with { CreatedAt = Started.ToLocalTime(), EndedAt = Ended.ToLocalTime() };
            using var row = new RailSessionViewModel(local, new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, At(Ended.AddDays(3).AddMinutes(30)));

            await Assert.That(row.Meta).IsEqualTo("3d ago · 3h 52m");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_ended_row_ages_in_days_and_hours() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var row = new RailSessionViewModel(ServerRow(), new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, At(new DateTime(2026, 10, 25, 9, 0, 0, DateTimeKind.Utc)));

            await Assert.That(row.Meta).IsEqualTo("2d 16h ago · 3h 52m");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_live_terminal_row_carries_the_chip_and_ages() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var time = At(Started.AddMinutes(25));
            using var row = new RailSessionViewModel(ServerRow(status: "active"), new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, time, sort: Observable.Return(RailSort.Created));

            await Assert.That(row.IsTerminalSession).IsTrue();
            await Assert.That(row.IsEnded).IsFalse();
            await Assert.That(row.Meta).IsEqualTo("25m ago");
            await Assert.That(RailSessionViewModel.TerminalTooltip).IsEqualTo("Started in a terminal, not hosted by a daemon");

            using var hosted = new RailSessionViewModel(ServerRow(status: "active", hosted: true), new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, time);
            await Assert.That(hosted.IsTerminalSession).IsFalse();
        });
    }

    /// The row's time is the one the rail orders by, in the same form on live and ended rows, so a
    /// live row between two ended ones reads in sequence under either sort.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_time_shown_follows_the_rail_sort() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var sort = new BehaviorSubject<RailSort>(RailSort.LastUpdated);
            var time = At(Ended.AddHours(2));
            using var ended = new RailSessionViewModel(ServerRow(), new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, time, sort: sort);
            using var live = new RailSessionViewModel(ServerRow(status: "active") with { LastActivityAt = Ended },
                new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, time, sort: sort);

            await Assert.That(ended.Meta).IsEqualTo("2h ago · 3h 52m");
            await Assert.That(live.Meta).IsEqualTo("2h ago");

            sort.OnNext(RailSort.Created);
            await Assert.That(ended.Meta).IsEqualTo("5h 52m ago · 3h 52m");
            await Assert.That(live.Meta).IsEqualTo("5h 52m ago");
        });
    }

    /// The server records an end apart from the last activity, and the rail sorts by the activity, so
    /// that is the time an ended row shows.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_ended_row_shows_its_last_activity_not_its_end() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var row = new RailSessionViewModel(ServerRow() with { LastActivityAt = Ended.AddHours(-1) },
                new BehaviorSubject<string?>(null), NoPending, NotStale, _ => { }, _ => { }, At(Ended.AddHours(2)));

            await Assert.That(row.Meta).IsEqualTo("3h ago · 3h 52m");
        });
    }

    /// Past a day the rows still count hours, or neighbours started 25h and 30h ago would both read
    /// "1d ago"; from a week on they count weeks.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_row_counts_hours_until_a_week() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var day = new RailSessionViewModel(ServerRow(), new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, At(Ended.AddHours(30)));
            using var overAWeek = new RailSessionViewModel(ServerRow(), new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, At(Ended.AddDays(8)));

            await Assert.That(day.Meta).IsEqualTo("1d 6h ago · 3h 52m");
            await Assert.That(overAWeek.Meta).IsEqualTo("1w ago · 3h 52m");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Owner_initials_show_for_another_users_row_only() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var theirs = new RailSessionViewModel(ServerRow() with { OwnerIsViewer = false }, new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, At(Ended));
            await Assert.That(theirs.OwnerInitials).IsEqualTo("TY");
            await Assert.That(theirs.ShowsOwner).IsTrue();
            await Assert.That(theirs.OwnerTooltip).IsEqualTo("Tony Young\nOwner");
            await Assert.That(theirs.OwnerAvatarUrl).IsEqualTo("https://avatars.example/u2");

            using var mine = new RailSessionViewModel(ServerRow() with { OwnerIsViewer = true }, new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, At(Ended));
            await Assert.That(mine.ShowsOwner).IsFalse();
            await Assert.That(mine.OwnerAvatarUrl).IsNull();

            using var nameless = new RailSessionViewModel(ServerRow() with { OwnerName = null, OwnerIsViewer = false }, new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, At(Ended));
            await Assert.That(nameless.ShowsOwner).IsTrue();
            await Assert.That(nameless.OwnerAvatarUrl).IsEqualTo("https://avatars.example/u2");

            using var unknown = new RailSessionViewModel(ServerRow(), new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, At(Ended));
            await Assert.That(unknown.ShowsOwner).IsTrue();
            await Assert.That(unknown.OwnerInitials).IsEqualTo("TY");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Repository_label_shows_only_when_not_grouped_by_repository() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var grouping = new BehaviorSubject<RailGrouping>(RailGrouping.Repository);
            using var row = new RailSessionViewModel(ServerRow(), new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, At(Ended), grouping: grouping);

            await Assert.That(row.RepoLabel).IsEqualTo("kurrent-io/kcap-cli");
            await Assert.That(row.ShowsRepo).IsFalse();
            grouping.OnNext(RailGrouping.Date);
            await Assert.That(row.ShowsRepo).IsTrue();

            using var noRepo = new RailSessionViewModel(ServerRow(repoName: null), new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, At(Ended), grouping: grouping);
            await Assert.That(noRepo.ShowsRepo).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Open_routes_a_server_row_to_the_server_opener() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var local = new List<string>();
            var remote = new List<string>();
            var server = new List<string>();
            using var row = new RailSessionViewModel(ServerRow(), new BehaviorSubject<string?>(null), NoPending, NotStale,
                local.Add, remote.Add, At(Ended), openServer: server.Add);

            row.OpenCommand.Execute().Subscribe();

            await Assert.That(server).IsEquivalentTo(["s1"]);
            await Assert.That(local).IsEmpty();
            await Assert.That(remote).IsEmpty();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_stale_server_row_reads_stale_and_its_name_says_what_stale_means() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var laneStale = new BehaviorSubject<bool>(false);
            using var fresh = new RailSessionViewModel(ServerRow(status: "active"), new BehaviorSubject<string?>(null), NoPending, laneStale,
                _ => { }, _ => { }, At(Started));
            using var idle = new RailSessionViewModel(ServerRow(status: "active", stale: true), new BehaviorSubject<string?>(null), NoPending, laneStale,
                _ => { }, _ => { }, At(Started));

            await Assert.That(fresh.Status.Label).IsEqualTo("Running");
            await Assert.That(fresh.RowAccessibleName).IsEqualTo("Desktop app RAM growth");
            await Assert.That(idle.Status.Label).IsEqualTo("Stale");
            await Assert.That(idle.RowAccessibleName).IsEqualTo("Desktop app RAM growth, Stale: No activity for over an hour");
            laneStale.OnNext(true);
            await Assert.That(fresh.Status.Label).IsEqualTo("Running");
            await Assert.That(fresh.RowAccessibleName).IsEqualTo($"Desktop app RAM growth, {RailSessionViewModel.LaneStaleNote}");
            await Assert.That(idle.RowAccessibleName)
                .IsEqualTo($"Desktop app RAM growth, Stale: No activity for over an hour, {RailSessionViewModel.LaneStaleNote}");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Simplified_row_updates_untitled_launch_stage_inline_pr_compact_age_buckets_and_terminal_notes() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var pending = AgentRow.FromPending(
                new PendingLaunchDto("p1", "claude", "/repo", null, Started, "session_created"), Repo);
            using var pendingVm = new RailSessionViewModel(pending, new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, At(Started));
            var stageTitleBefore = pendingVm.DisplayTitle;
            var notified = new List<string?>();
            pendingVm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);
            pendingVm.Update(AgentRow.FromPending(
                new PendingLaunchDto("p1", "claude", "/repo", null, Started, "spawned"), Repo));
            await Assert.That(pendingVm.DisplayTitle).IsNotEqualTo(stageTitleBefore);
            await Assert.That(pendingVm.DisplayTitle).IsEqualTo(LaunchStages.Label("spawned"));
            await Assert.That(notified).Contains(nameof(RailSessionViewModel.DisplayTitle));

            using var summaries = new BehaviorSubject<IReadOnlyDictionary<string, RailPullRequestSummary>>(
                new Dictionary<string, RailPullRequestSummary> {
                    ["s1"] = new([new(PullRequestWire.Subject(FakePullRequestSource.Link(42)), "PR", "Open")]),
                });
            using var doneWithPr = new RailSessionViewModel(ServerRow(), new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, At(Ended.AddDays(95)), pullRequests: summaries);
            await Assert.That(doneWithPr.HasSimplifiedSubline).IsFalse();
            await Assert.That(doneWithPr.ShowsInlinePullRequest).IsTrue();
            await Assert.That(doneWithPr.CompactAge).IsEqualTo("3mo");

            doneWithPr.Update(ServerRow(status: "active"));
            await Assert.That(doneWithPr.IsTerminalSession).IsTrue();
            await Assert.That(doneWithPr.CompactSubtleMeta).Contains("terminal");
            await Assert.That(doneWithPr.HasSimplifiedSubline).IsTrue();
            await Assert.That(doneWithPr.ShowsInlinePullRequest).IsFalse();

            using var yearOld = new RailSessionViewModel(ServerRow(), new BehaviorSubject<string?>(null), NoPending, NotStale,
                _ => { }, _ => { }, At(Ended.AddDays(400)));
            await Assert.That(yearOld.CompactAge).IsEqualTo("1y");
        });
    }
}
