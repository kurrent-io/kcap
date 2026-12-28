using System.Collections.Frozen;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Handoff;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;
using DynamicData;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// Every test runs inside AvaloniaSession.WithImmediateRxScheduler, the process-global scheduler
/// HomeViewModelTests pins, so each carries [NotInParallel("AvaloniaSession")].
public class HandoffComposerViewModelTests {
    const string SessionId = "s1";
    const string Checkout = "/w/widgets";
    const string LaunchedId = FakeHandoffLaunchClient.LaunchedId;
    const string Sha = FakeHandoffProbeOps.Sha;

    static readonly HandoffLaunchStart AttachedStart = FakeHandoffProbeOps.AttachedStart;

    static HandoffProbeReplyDto Reply(HandoffLaunchStart start, string completeness = "Unconfirmed", IReadOnlyList<string>? missing = null) =>
        FakeHandoffProbeOps.Reply(start, completeness, missing);

    const string StartChanged = "The branch changed after it was checked, so nothing was started. Check the new starting point and start again.";
    const string SourceUnavailable = HandoffFailureText.SourceUnavailable;

    sealed class Rig : IDisposable {
        public FakeDaemonClientService Daemon { get; } = new();
        public FakeHandoffLaunchClient Launch { get; } = new();
        public FakeServerSessionsService Sessions { get; } = new();
        public FakeHandoffProbeOps Ops { get; } = new();
        public ScriptedUploader Uploader { get; } = new();
        public Subject<LaunchFailure> Failures { get; } = new();
        public BehaviorSubject<ServerLaneStatus> Lane { get; } = new(new ServerLaneStatus(ServerLaneState.Connected));
        public FakeAgentDirectory Directory { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public Dictionary<string, string> Origins { get; } = new() { [Checkout] = "https://github.com/acme/widgets.git" };
        public HandoffDrafts Drafts { get; }
        int Generation = 7;
        public List<(string Id, AgentOrigin Origin, int Generation)> Opened { get; } = [];
        public List<string> Closed { get; } = [];
        public List<string> Reopened { get; } = [];
        public RecordingNotifier Notifier { get; } = new();
        /// What ReopenServerSessionAsync answers: false is a pin that failed or a navigation while it read.
        public bool ReopenOpens = true;
        /// The repositories this machine knows besides the session's own checkout.
        public List<string> Candidates { get; } = [];
        /// The app's server, which FakeDaemonClientService.Snap's daemon is connected to by default.
        public string? AppServerUrl = "http://localhost:9999";
        /// This app's machine id; a session recorded under it can be resumed here.
        public string? MachineId;
        /// The epochs ParkSignedOut was asked to park, which signs the lane out as the real one does.
        public List<int> Parked { get; } = [];
        /// The local daemon's accounts; null until a test offers them.
        public BehaviorSubject<AccountsSnapshotDto?> Accounts { get; } = new(null);
        bool OffersAccounts;
        public AppStateStore? Memory;

        void Park(int epoch) {
            Parked.Add(epoch);
            Lane.OnNext(new ServerLaneStatus(ServerLaneState.SignedOut, Epoch: epoch + 1));
        }
        public RepoSessionDto Session = new() {
            SessionId = SessionId, Status = "ended", Vendor = "codex", Cwd = Checkout, Title = "Fix the widgets",
            Branch = "feature/x", StartedAt = DateTimeOffset.UnixEpoch, LastActivityAt = DateTimeOffset.UnixEpoch,
        };
        readonly List<HandoffComposerViewModel> _built = [];

        public Rig() {
            Daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(supportedVendors: ["claude", "codex"]));
            Daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null,
                ["input/1", "input/2", HandoffWire.Capability, HandoffWire.LocalProbeCapability]));
            Sessions.HandoffContext = new HandoffContextDto(SessionId, "acme", "widgets", "feature/x", null, ["c1"]);
            Drafts = new HandoffDrafts(Failures, Directory, Time);
        }

        /// MainWindowViewModel.OpenSessionIfCurrent: refused under a stale generation, and an open moves it on.
        void Open(string id, AgentOrigin origin, int generation) {
            Opened.Add((id, origin, generation));
            if (generation != Generation) return;
            Generation++;
            Current = id;
        }

        /// What the window shows, as MainWindowViewModel tracks it.
        string? Current;

        /// MainWindowViewModel.CloseFailedLaunch: closes only the failed launch's own workspace, and
        /// the close is a navigation.
        public bool CloseClosesNothing;

        void Close(string id) {
            Closed.Add(id);
            if (CloseClosesNothing || Current != id) return;
            Current = null;
            Generation++;
        }

        Task<bool> Reopen(string sessionId, PinPresentation presentation) {
            Reopened.Add(sessionId);
            if (!ReopenOpens) return Task.FromResult(false);
            Current = sessionId;
            Generation++;
            return Task.FromResult(true);
        }

        public void Navigate() {
            Current = "elsewhere";
            Generation++;
        }

        public HandoffComposerViewModel Build() {
            var vm = new HandoffComposerViewModel(
                Session, Daemon, Launch, Sessions, Ops,
                new LocalCheckoutFinder(new RepoIdentityResolver(root => Origins.GetValueOrDefault(root)), mainRoot: p => p),
                _ => Task.FromResult<IReadOnlyList<string>>(Candidates),
                Drafts, Lane, Uploader, Directory,
                () => Generation, Open,
                Close, Reopen, Notifier, AppServerUrl, onUnauthorized: Park, time: Time, localMachineId: () => MachineId,
                accounts: OffersAccounts ? new AccountReadings(Accounts, Observable.Return<IReadOnlyList<DaemonAccountsDto>>([]), Observable.Return(DateTimeOffset.UnixEpoch)) : null,
                accountMemory: Memory);
            _built.Add(vm);
            return vm;
        }

        public async Task<HandoffComposerViewModel> ReadyAsync() {
            var vm = Build();
            await vm.InitializeAsync(CancellationToken.None);
            return vm;
        }

        public void Dispose() {
            foreach (var vm in _built) vm.Dispose();
            Drafts.Dispose();
            Directory.Dispose();
            Sessions.Dispose();
            Failures.Dispose();
            Lane.Dispose();
            Accounts.Dispose();
        }

        /// A claude session over a daemon that streams accounts, before any snapshot arrives.
        public void UseAccounts() {
            OffersAccounts = true;
            Session = Session with { Vendor = "claude" };
            Daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null,
                ["input/1", "input/2", HandoffWire.Capability, HandoffWire.LocalProbeCapability, AccountsService.Capability]));
        }
    }

    static AccountViewDto Account(string id, string label) => new(id, "claude", "/u/." + label, "/u/." + label, label, "recording");

    static AccountsSnapshotDto AccountsSnapshot(params AccountViewDto[] accounts) =>
        new("host-1", 1, accounts, [new("claude", "/u/.claude", "/u/.claude")]);

    static readonly AccountViewDto Home = Account("a1", "home");
    static readonly AccountViewDto Work = Account("a2", "work");

    static StagedAttachment Chip(string name) => new(name, "image/png", new byte[] { 1, 2, 3 });

    static AgentRow Row(string id) =>
        AgentRow.FromLocal(
            new AgentStatusDto(id, "agent", "codex", Checkout, "Running",
                FlowRunId: null, FlowRole: null, Requester: null, CreatedAt: DateTime.UtcNow, Model: null,
                RequesterDisplay: null),
            new RepoIdentity("repo:acme/widgets", "acme/widgets"));

    static Task Run(Func<Rig, Task> body) => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var rig = new Rig();
        await body(rig);
    });

    /// For a test that sets Rig.Memory: the memory loads on a pool thread, and Run's scheduler would apply it there,
    /// racing the test over state only the UI thread may touch.
    static Task RunOnUi(Func<Rig, Task> body) => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = new Rig();
        await body(rig);
    });

    // ---- eligibility ----

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(ServerReadOutcome.Failed)]
    [Arguments(ServerReadOutcome.Unavailable)]
    public Task An_unreadable_context_disables_hand_off_as_unavailable(ServerReadOutcome outcome) => Run(async rig => {
        rig.Sessions.HandoffContextOutcome = outcome;
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.DisabledReason).IsEqualTo(HandoffComposerViewModel.ContextUnavailable);
        await Assert.That(rig.Ops.Probes).IsEmpty();
        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_old_server_is_disabled_with_the_reason() => Run(async rig => {
        rig.Launch.Features = FrozenSet<string>.Empty;
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.DisabledReason).IsEqualTo("Your kcap server doesn't support hand-off yet");
        await Assert.That(rig.Ops.Probes).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_old_daemon_is_disabled_with_the_reason() => Run(async rig => {
        rig.Daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["input/1", "input/2"]));
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.DisabledReason).IsEqualTo("Your local kcap daemon doesn't support hand-off yet. Update kcap to use it.");
        await Assert.That(rig.Ops.Probes).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task No_local_checkout_is_disabled_with_the_reason() => Run(async rig => {
        rig.Origins.Clear();
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.DisabledReason).IsEqualTo("There's no checkout of acme/widgets on this machine");
        await Assert.That(rig.Ops.Probes).IsEmpty();
    });

    // The daemon checks a checkout by its origin, which a repository with no remote does not have.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_repository_with_no_remote_is_disabled_with_the_reason() => Run(async rig => {
        rig.Sessions.HandoffContext = new HandoffContextDto(SessionId, "local~0123456789abcdef0123", "widgets", "feature/x", null, ["c1"]);
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.DisabledReason).IsEqualTo(HandoffComposerViewModel.NoRemote);
        await Assert.That(rig.Ops.Probes).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_reasons_are_checked_server_then_daemon_then_checkout() => Run(async rig => {
        rig.Launch.Features = FrozenSet<string>.Empty;
        rig.Daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["input/2"]));
        rig.Origins.Clear();

        await Assert.That((await rig.ReadyAsync()).DisabledReason).IsEqualTo("Your kcap server doesn't support hand-off yet");
        rig.Launch.Features = FrozenSet.Create("handoff/1");
        await Assert.That((await rig.ReadyAsync()).DisabledReason).IsEqualTo("Your local kcap daemon doesn't support hand-off yet. Update kcap to use it.");
        rig.Daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, [HandoffWire.Capability]));
        await Assert.That((await rig.ReadyAsync()).DisabledReason).IsEqualTo("There's no checkout of acme/widgets on this machine");
    });

    // ---- probe ----

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_probe_start_sets_the_strip_label() => Run(async rig => {
        const string prefix = "New session in a fresh worktree";
        (HandoffLaunchStart Start, string Label)[] cases = [
            (AttachedStart, $"{prefix} on feature/x"),
            (Detached(nameof(HandoffSource.Branch), "feature/x", nameof(HandoffDetachReason.CheckedOutElsewhere)),
                $"{prefix}, detached at abcdef1 of feature/x (checked out in another worktree)"),
            (Detached(nameof(HandoffSource.Branch), "feature/x", nameof(HandoffDetachReason.LocalBranchDiverged)),
                $"{prefix}, detached at abcdef1 of feature/x (your local branch has diverged)"),
            (Detached(nameof(HandoffSource.ForkPullRequest), "patch-1", nameof(HandoffDetachReason.ForkHead)) with { HeadIsFork = true, HeadOwner = "octo", HeadRepo = "widgets" },
                $"{prefix}, detached at abcdef1 of octo:patch-1 (a fork)"),
            (Detached(nameof(HandoffSource.DefaultBranch), "main", nameof(HandoffDetachReason.BranchAbsent)),
                $"{prefix}, detached at abcdef1 of main (feature/x isn't on origin)"),
        ];

        foreach (var (start, label) in cases) {
            rig.Ops.Next = Reply(start);
            var vm = await rig.ReadyAsync();
            await Assert.That(vm.StripLabel).IsEqualTo(label);
            var branch = start.HeadIsFork ? $"{start.HeadOwner}:{start.Branch}" : start.Branch;
            var summary = $"Starting from {branch} at abcdef1";
            if (start.Checkout == nameof(HandoffCheckout.Detached)) summary += " · No branch checked out";
            await Assert.That(vm.StripSummary).IsEqualTo(summary);
            await Assert.That(vm.DisabledReason).IsNull();
            await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsTrue();
        }

        static HandoffLaunchStart Detached(string source, string branch, string reason) =>
            AttachedStart with { Checkout = nameof(HandoffCheckout.Detached), Source = source, Branch = branch, DetachReason = reason };
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_fork_target_uses_the_head_ref_and_carries_the_head_repository() => Run(async rig => {
        rig.Sessions.HandoffContext = rig.Sessions.HandoffContext! with {
            PullRequest = new HandoffPullRequestDto(42, "t", "open", "patch-1", "deadbeef", "octo", "widgets-fork", true),
        };
        await rig.ReadyAsync();

        var probe = rig.Ops.Probes.Single();
        await Assert.That(probe.Branch).IsEqualTo("patch-1");
        await Assert.That(probe.PullRequestNumber).IsEqualTo(42);
        await Assert.That(probe.HeadIsFork).IsTrue();
        await Assert.That(probe.HeadOwner).IsEqualTo("octo");
        await Assert.That(probe.HeadRepo).IsEqualTo("widgets-fork");
        await Assert.That(probe.RepoPath).IsEqualTo(Checkout);
        await Assert.That(probe.RepoOwner).IsEqualTo("acme");
        await Assert.That(probe.RepoName).IsEqualTo("widgets");
        await Assert.That(probe.SessionCommits!).IsEquivalentTo(["c1"]);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_same_repository_pr_uses_the_head_ref_without_a_fork() => Run(async rig => {
        rig.Sessions.HandoffContext = rig.Sessions.HandoffContext! with {
            PullRequest = new HandoffPullRequestDto(42, "t", "open", "feature/pr", "deadbeef", "acme", "widgets", false),
        };
        await rig.ReadyAsync();

        var probe = rig.Ops.Probes.Single();
        await Assert.That(probe.Branch).IsEqualTo("feature/pr");
        await Assert.That(probe.PullRequestNumber).IsEqualTo(42);
        await Assert.That(probe.HeadIsFork).IsFalse();
        await Assert.That(probe.HeadOwner).IsNull();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_pr_head_in_an_unrelated_repository_falls_back_to_the_recorded_branch() => Run(async rig => {
        rig.Sessions.HandoffContext = rig.Sessions.HandoffContext! with {
            PullRequest = new HandoffPullRequestDto(42, "t", "open", "elsewhere", "deadbeef", "stranger", "other", false),
        };
        await rig.ReadyAsync();

        var probe = rig.Ops.Probes.Single();
        await Assert.That(probe.Branch).IsEqualTo("feature/x");
        await Assert.That(probe.PullRequestNumber).IsNull();
        await Assert.That(probe.HeadIsFork).IsFalse();
        await Assert.That(probe.HeadOwner).IsNull();
        await Assert.That(probe.HeadRepo).IsNull();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_checkout_the_daemon_cannot_read_disables_start() => Run(async rig => {
        rig.Ops.Next = new HandoffProbeReplyDto(null, "git rev-parse failed", null, null, null);
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.DisabledReason).IsEqualTo(HandoffComposerViewModel.CheckoutUnreadable);
        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsFalse();
    });

    /// The refusal keeps its own line, so the re-probe's reason is not hidden behind it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_reprobe_after_a_refusal_shows_its_own_reason_beside_the_refusal() => Run(async rig => {
        rig.Launch.Next = new LaunchOutcome(false, null, "handoff_start_changed: feature/x moved");
        var vm = await rig.ReadyAsync();
        rig.Ops.Answer = request => request.LocalOnly
            ? new HandoffProbeReplyDto(HandoffRefusals.InvalidTarget, null, null, null, null)
            : Reply(AttachedStart);

        await vm.StartCommand.Execute();
        await vm.PendingEvaluationForTesting;

        await Assert.That(vm.Error).IsEqualTo(StartChanged);
        await Assert.That(vm.DisabledReason).IsEqualTo(HandoffComposerViewModel.InvalidTarget);
    });

    // ---- origin ----

    const string MovedSha = "1234567890abcdef1234567890abcdef12345678";

    /// Showing the composer, which stopping a session does, is no request to reach off the machine.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_composer_probes_only_the_checkouts_own_refs() => Run(async rig => {
        var vm = await rig.ReadyAsync();

        await Assert.That(rig.Ops.Probes.Single().LocalOnly).IsTrue();
        await Assert.That(vm.ProbedStart).IsEqualTo(AttachedStart);
        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsTrue();
    });

    /// A daemon that cannot probe offline fetches whatever the request says, so it is asked nothing until Start.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_daemon_without_the_offline_probe_is_asked_nothing_until_start() => Run(async rig => {
        rig.Daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["input/1", "input/2", HandoffWire.Capability]));
        var vm = await rig.ReadyAsync();

        await Assert.That(rig.Ops.Probes).IsEmpty();
        await Assert.That(vm.StripLabel).IsEqualTo(HandoffComposerViewModel.OriginDecidesLabel);
        await Assert.That(vm.StartsFromOrigin).IsTrue();
        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsTrue();

        await vm.StartCommand.Execute();

        await Assert.That(rig.Ops.Probes.Single().LocalOnly).IsFalse();
        await Assert.That(rig.Launch.Requests.Single().Handoff).IsEqualTo(AttachedStart with { SourceSessionId = SessionId });
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Start_reads_origin_once_before_launching() => Run(async rig => {
        var vm = await rig.ReadyAsync();

        await vm.StartCommand.Execute();

        await Assert.That(rig.Ops.Probes.Select(p => p.LocalOnly).ToArray()).IsEquivalentTo([true, false], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Launch.Requests.Single().Handoff).IsEqualTo(AttachedStart with { SourceSessionId = SessionId });
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_start_only_origin_can_name_launches_from_its_answer() => Run(async rig => {
        rig.Ops.Answer = request => request.LocalOnly
            ? new HandoffProbeReplyDto(null, null, null, null, null, NeedsOrigin: true)
            : Reply(AttachedStart);
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.ProbedStart).IsNull();
        await Assert.That(vm.StartsFromOrigin).IsTrue();
        await Assert.That(vm.StripLabel).IsEqualTo(HandoffComposerViewModel.OriginDecidesLabel);
        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsTrue();

        await vm.StartCommand.Execute();

        await Assert.That(rig.Launch.Requests.Single().Handoff).IsEqualTo(AttachedStart with { SourceSessionId = SessionId });
    });

    /// One Start launches from origin's answer even when origin moved on from the start the strip showed.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_start_origin_has_moved_launches_from_origin_on_the_first_start() => Run(async rig => {
        var moved = AttachedStart with { StartSha = MovedSha };
        rig.Ops.Answer = request => Reply(request.LocalOnly ? AttachedStart : moved);
        var vm = await rig.ReadyAsync();

        await vm.StartCommand.Execute();

        await Assert.That(vm.Error).IsNull();
        await Assert.That(vm.ProbedStart).IsEqualTo(moved);
        await Assert.That(rig.Launch.Requests.Single().Handoff!.StartSha).IsEqualTo(MovedSha);
        await Assert.That(rig.Ops.Probes.Count(p => !p.LocalOnly)).IsEqualTo(1);
    });

    /// A private origin with no git credentials on the machine, which git reports over two lines.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_origin_that_cannot_be_read_at_start_says_so_in_one_line_and_keeps_start() => Run(async rig => {
        rig.Ops.Answer = request => request.LocalOnly
            ? Reply(AttachedStart)
            : new HandoffProbeReplyDto(null,
                "fatal: Cannot prompt because user interactivity has been disabled.\n"
              + "fatal: could not read Username for 'https://github.com': terminal prompts disabled", null, null, null);
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";

        await vm.StartCommand.Execute();

        await Assert.That(rig.Launch.Requests).IsEmpty();
        await Assert.That(vm.Error).IsEqualTo(HandoffComposerViewModel.OriginSignInNeeded);
        await Assert.That(vm.DisabledReason).IsNull();
        await Assert.That(vm.Text).IsEqualTo("carry on");
        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsTrue();
    });

    /// Nothing is captured while origin is read, so a composer that goes meanwhile keeps the draft as unsent.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_composer_disposed_while_origin_is_read_keeps_the_draft_and_launches_nothing() => Run(async rig => {
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        var origin = new TaskCompletionSource<HandoffProbeReplyDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Ops.Gate = origin;

        var starting = vm.StartCommand.Execute().ToTask();
        await WaitUntilAsync(() => rig.Ops.Probes.Count == 2, what: "the read of origin");
        vm.Dispose();
        origin.SetResult(Reply(AttachedStart));
        await starting;

        await Assert.That(rig.Launch.Requests).IsEmpty();
        rig.Ops.Gate = null;
        await Assert.That((await rig.ReadyAsync()).Text).IsEqualTo("carry on");
    });

    [Test]
    [Arguments("fatal: Cannot prompt because user interactivity has been disabled.\nfatal: could not read Username for 'https://github.com': terminal prompts disabled", "sign-in")]
    [Arguments("remote: Invalid username or password.\nfatal: Authentication failed for 'https://github.com/acme/widgets.git/'", "sign-in")]
    [Arguments("fatal: unable to access 'https://github.com/acme/widgets.git/': The requested URL returned error: 403", "sign-in")]
    [Arguments("remote: Repository not found.\nfatal: repository 'https://github.com/acme/widgets.git/' not found", "sign-in")]
    [Arguments("git@github.com: Permission denied (publickey).\nfatal: Could not read from remote repository.", "sign-in")]
    [Arguments("fatal: unable to access 'https://github.com/acme/widgets.git/': Could not resolve host: github.com", "offline")]
    [Arguments("ssh: connect to host github.com port 22: Connection refused", "offline")]
    [Arguments("timed out waiting for origin", "timeout")]
    [Arguments("git fetch timed out after 120s", "timeout")]
    [Arguments("fatal: something new\nand more", "other")]
    [Arguments("", "other")]
    public async Task A_failed_read_of_origin_is_worded_in_one_line(string detail, string kind) {
        var worded = HandoffComposerViewModel.OriginUnreachable(detail);

        await Assert.That(worded).IsEqualTo(kind switch {
            "sign-in" => HandoffComposerViewModel.OriginSignInNeeded,
            "offline" => HandoffComposerViewModel.OriginOffline,
            "timeout" => HandoffComposerViewModel.OriginTimedOut,
            _ => HandoffComposerViewModel.OriginUnreadable,
        });
        await Assert.That(worded).DoesNotContain("\n");
        await Assert.That(worded).DoesNotContain("fatal");
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_probe_in_flight_says_it_is_checking() => Run(async rig => {
        var gate = new TaskCompletionSource<HandoffProbeReplyDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Ops.Gate = gate;
        var vm = rig.Build();

        var evaluating = vm.InitializeAsync(CancellationToken.None);
        await Assert.That(vm.Progress).IsEqualTo("Checking where the new session would start…");
        await Assert.That(vm.DisabledReason).IsNull();
        gate.SetResult(Reply(AttachedStart));
        await evaluating;

        await Assert.That(vm.Progress).IsNull();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_connecting_daemon_says_it_is_waiting() => Run(async rig => {
        rig.Daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connecting, null, null));
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.Progress).IsEqualTo("Waiting for your local kcap daemon…");
        await Assert.That(vm.DisabledReason).IsNull();
        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Missing_commits_set_the_completeness_note() => Run(async rig => {
        rig.Ops.Next = Reply(AttachedStart, nameof(HandoffCompleteness.PartlyMissing), ["c1", "c2"]);
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.CompletenessNote).IsEqualTo("Part of the session's work is missing: 2 commits");
        await Assert.That(vm.WorkMissingOrUnconfirmed).IsTrue();

        rig.Ops.Next = Reply(AttachedStart, nameof(HandoffCompleteness.Unconfirmed));
        var unconfirmed = await rig.ReadyAsync();
        await Assert.That(unconfirmed.CompletenessNote).IsEqualTo("Previous session may have unpushed work");
        await Assert.That(unconfirmed.WorkMissingOrUnconfirmed).IsTrue();
    });

    // ---- launch ----

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Start_sends_the_probed_start_and_source() => Run(async rig => {
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        await vm.StartCommand.Execute();

        var request = rig.Launch.Requests.Single();
        await Assert.That(request.Handoff).IsEqualTo(AttachedStart with { SourceSessionId = SessionId });
        await Assert.That(request.Handoff!.StartSha).IsEqualTo(Sha);
        await Assert.That(request.RepoPath).IsEqualTo(Checkout);
        await Assert.That(request.DaemonName).IsEqualTo(rig.Daemon.DaemonName);
        await Assert.That(request.Vendor).IsEqualTo("codex");
        await Assert.That(request.Prompt).IsEqualTo("carry on");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Attachments_are_uploaded_and_sent() => Run(async rig => {
        rig.Uploader.Next = new UploadOutcome(UploadKind.Uploaded, ["u1"], null);
        var vm = await rig.ReadyAsync();
        var chip = Chip("a.png");
        vm.Tray.AddAll([chip]);
        await vm.StartCommand.Execute();

        await Assert.That(rig.Uploader.Calls.Single().Single()).IsSameReferenceAs(chip);
        await Assert.That(rig.Launch.Requests.Single().AttachmentIds!).IsEquivalentTo(["u1"]);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_immediate_refusal_keeps_text_and_attachments_and_reprobes() => Run(async rig => {
        rig.Launch.Next = new LaunchOutcome(false, null, "handoff_source_unavailable");
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        vm.Tray.AddAll([Chip("a.png")]);
        await vm.StartCommand.Execute();

        await Assert.That(vm.Text).IsEqualTo("carry on");
        await Assert.That(vm.Tray.Count).IsEqualTo(1);
        await Assert.That(vm.Error).IsEqualTo(SourceUnavailable);
        await Assert.That(rig.Ops.Probes.Select(p => p.LocalOnly).ToArray())
            .IsEquivalentTo([true, false, true], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Directory.Placeholders).IsEmpty();
        await Assert.That(rig.Opened).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_delayed_failure_reopens_the_source_with_the_draft() => Run(async rig => {
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        var chip = Chip("a.png");
        await vm.Choices.ChooseHarnessAsync("claude");
        vm.Choices.SelectedModel = "claude-opus-5";
        vm.Choices.SelectedEffort = "high";
        vm.Tray.Restore([chip]);
        await vm.StartCommand.Execute();
        await Assert.That(rig.Opened.Count).IsEqualTo(1);
        // Opening the new session tears the source's workspace down.
        vm.Dispose();

        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_start_changed"));

        await Assert.That(rig.Closed).IsEquivalentTo([LaunchedId]);
        await Assert.That(rig.Reopened).IsEquivalentTo([SessionId]);
        await Assert.That(rig.Directory.RemovedPlaceholders).IsEquivalentTo([LaunchedId]);

        var reopened = await rig.ReadyAsync();
        await Assert.That(reopened.Text).IsEqualTo("carry on");
        await Assert.That(reopened.Tray.Items.Single()).IsSameReferenceAs(chip);
        await Assert.That(reopened.Choices.SelectedVendor).IsEqualTo("claude");
        await Assert.That(reopened.Choices.SelectedModel).IsEqualTo("claude-opus-5");
        await Assert.That(reopened.Choices.SelectedEffort).IsEqualTo("high");
        await Assert.That(reopened.Error).IsEqualTo(StartChanged);
        await Assert.That(rig.Ops.Probes.Count).IsEqualTo(3);
    });

    const string StartChangedNotice =
        "The hand-off of Fix the widgets didn't start: The branch changed after it was checked, so nothing was started. "
      + "Check the new starting point and start again. Your message is back in that session.";

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_reopened_source_posts_no_notice() => Run(async rig => {
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        await vm.StartCommand.Execute();
        vm.Dispose();

        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_start_changed"));

        await Assert.That(rig.Reopened).IsEquivalentTo([SessionId]);
        await Assert.That(rig.Notifier.Notified).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_source_that_cannot_be_reopened_posts_a_notice() => Run(async rig => {
        rig.ReopenOpens = false;
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        await vm.StartCommand.Execute();
        vm.Dispose();

        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_start_changed"));

        await Assert.That(rig.Reopened).IsEquivalentTo([SessionId]);
        await Assert.That(rig.Notifier.Notified).IsEquivalentTo([StartChangedNotice]);
        await Assert.That((await rig.ReadyAsync()).Text).IsEqualTo("carry on");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_delayed_failure_after_navigating_away_posts_a_notice() => Run(async rig => {
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        await vm.StartCommand.Execute();
        vm.Dispose();
        rig.Navigate();

        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_start_changed: feature/x moved"));

        await Assert.That(rig.Notifier.Notified).IsEquivalentTo([StartChangedNotice]);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_untitled_source_is_named_by_its_id_prefix() => Run(async rig => {
        rig.Session = rig.Session with { SessionId = "0123456789abcdef", Title = null };
        rig.Sessions.HandoffContext = rig.Sessions.HandoffContext! with { SessionId = "0123456789abcdef" };
        var vm = await rig.ReadyAsync();
        await vm.StartCommand.Execute();
        vm.Dispose();
        rig.Navigate();

        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_source_unavailable"));

        await Assert.That(rig.Notifier.Notified.Single()).StartsWith("The hand-off of 01234567 didn't start: The original session is no longer available for handoff.");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_failure_before_StartAsync_returns_is_still_matched() => Run(async rig => {
        rig.Launch.During = _ => rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_start_changed"));
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        vm.Tray.AddAll([Chip("a.png")]);
        await vm.StartCommand.Execute();

        await Assert.That(vm.Text).IsEqualTo("carry on");
        await Assert.That(vm.Tray.Count).IsEqualTo(1);
        await Assert.That(vm.Error).IsEqualTo(StartChanged);
        await Assert.That(rig.Directory.Placeholders).IsEmpty();
        await Assert.That(rig.Opened).IsEmpty();
        await Assert.That(rig.Reopened).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_started_handoff_adds_a_placeholder_and_opens_it() => Run(async rig => {
        rig.Launch.During = _ => rig.Navigate();
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        await vm.StartCommand.Execute();

        var placeholder = rig.Directory.Placeholders.Single();
        await Assert.That(placeholder.Id).IsEqualTo(LaunchedId);
        await Assert.That(placeholder.Vendor).IsEqualTo("codex");
        await Assert.That(placeholder.RepoPath).IsEqualTo(Checkout);
        await Assert.That(rig.Opened).IsEquivalentTo([(LaunchedId, AgentOrigin.Local, 7)]);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_confirmed_launch_drops_the_draft() => Run(async rig => {
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        await vm.StartCommand.Execute();

        rig.Directory.Rows.AddOrUpdate(Row(LaunchedId));
        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "too late"));

        await Assert.That(rig.Reopened).IsEmpty();
        await Assert.That(rig.Closed).IsEmpty();
        await Assert.That(rig.Drafts.TakeFailed(SessionId)).IsNull();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_delayed_failure_after_navigating_away_keeps_the_draft_without_moving_the_user() => Run(async rig => {
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        await vm.StartCommand.Execute();
        vm.Dispose();
        rig.Navigate();

        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_start_changed: feature/x moved"));

        await Assert.That(rig.Closed).IsEquivalentTo([LaunchedId]);
        await Assert.That(rig.Reopened).IsEmpty();
        var later = await rig.ReadyAsync();
        await Assert.That(later.Text).IsEqualTo("carry on");
        await Assert.That(later.Error).IsEqualTo(StartChanged);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_live_source_composer_takes_its_failed_draft_back_once() => Run(async rig => {
        // The user navigates while the launch is in flight, so the open is refused and the composer stays.
        rig.Launch.During = _ => rig.Navigate();
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        var chip = Chip("a.png");
        vm.Tray.Restore([chip]);
        await vm.Choices.ChooseHarnessAsync("claude");
        vm.Choices.SelectedEffort = "low";
        await vm.StartCommand.Execute();
        await Assert.That(vm.Text).IsEqualTo("");

        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_start_changed: feature/x moved"));

        await Assert.That(vm.Text).IsEqualTo("carry on");
        await Assert.That(vm.Tray.Items.Single()).IsSameReferenceAs(chip);
        await Assert.That(vm.Choices.SelectedVendor).IsEqualTo("claude");
        await Assert.That(vm.Choices.SelectedEffort).IsEqualTo("low");
        await Assert.That(vm.Error).IsEqualTo(StartChanged);
        await vm.PendingEvaluationForTesting;
        await Assert.That(rig.Ops.Probes.Count).IsEqualTo(3);
        await Assert.That(rig.Reopened).IsEmpty();
        await Assert.That((await rig.ReadyAsync()).Text).IsEqualTo("");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_disconnected_server_reads_as_unreachable_and_rechecks_on_connect() => Run(async rig => {
        rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.Retrying));
        rig.Launch.Features = FrozenSet<string>.Empty;
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.DisabledReason).IsEqualTo("Couldn't reach your kcap server");
        await Assert.That(rig.Ops.Probes).IsEmpty();

        rig.Launch.Features = FrozenSet.Create("handoff/1");
        rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.Connected));
        await vm.PendingEvaluationForTesting;

        await Assert.That(vm.DisabledReason).IsNull();
        await Assert.That(rig.Ops.Probes.Count).IsEqualTo(1);
        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsTrue();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_signed_out_lane_asks_for_a_sign_in() => Run(async rig => {
        rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.SignedOut));
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.DisabledReason).IsEqualTo("Sign in to your kcap server to hand off");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Refusal_codes_are_worded_without_the_code() => Run(async rig => {
        (string Reason, string? Worded)[] cases = [
            ("handoff_start_changed: feature/x is at 1a2b, not 3c4d", StartChanged),
            ("handoff_source_unavailable: The session to continue cannot be read.", SourceUnavailable),
            ("invalid_handoff: the block is incomplete",
                "Your local kcap daemon couldn't start this hand-off, so nothing was started. Update kcap and try again."),
            ("repo_mismatch", HandoffFailureText.RepoMismatch),
            ("repo_not_allowed", HandoffFailureText.RepoNotAllowed),
            ("some_new_code: the thing broke", null),
            ("some_new_code", null),
        ];
        foreach (var (reason, worded) in cases) {
            rig.Launch.Next = new LaunchOutcome(false, null, reason);
            var vm = await rig.ReadyAsync();
            await vm.StartCommand.Execute();
            var code = reason.Split(':')[0];
            await Assert.That(vm.Error).IsNotNull();
            await Assert.That(vm.Error!).DoesNotContain(code);
            if (worded is not null) await Assert.That(vm.Error).IsEqualTo(worded);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_composer_disposed_during_a_refused_launch_holds_the_draft_for_the_source() => Run(async rig => {
        rig.Launch.Next = new LaunchOutcome(false, null, "handoff_source_unavailable: gone");
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        var chip = Chip("a.png");
        vm.Tray.Restore([chip]);
        rig.Launch.During = _ => { rig.Navigate(); vm.Dispose(); };

        await vm.StartCommand.Execute();

        await Assert.That(rig.Ops.Probes.Count).IsEqualTo(2);
        var next = await rig.ReadyAsync();
        await Assert.That(next.Text).IsEqualTo("carry on");
        await Assert.That(next.Tray.Items.Single()).IsSameReferenceAs(chip);
        await Assert.That(next.Error).IsEqualTo(SourceUnavailable);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_composer_disposed_during_its_launch_leaves_a_delayed_failure_for_the_source() => Run(async rig => {
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        var chip = Chip("a.png");
        vm.Tray.Restore([chip]);
        rig.Launch.During = _ => { rig.Navigate(); vm.Dispose(); };

        await vm.StartCommand.Execute();
        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_start_changed: moved"));

        await Assert.That(vm.Text).IsEqualTo("carry on");
        await Assert.That(rig.Reopened).IsEmpty();
        var next = await rig.ReadyAsync();
        await Assert.That(next.Text).IsEqualTo("carry on");
        await Assert.That(next.Tray.Items.Single()).IsSameReferenceAs(chip);
        await Assert.That(next.Error).IsEqualTo(StartChanged);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_composer_disposed_during_its_launch_leaves_an_early_failure_for_the_source() => Run(async rig => {
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        rig.Launch.During = _ => {
            rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_start_changed: moved"));
            vm.Dispose();
        };

        await vm.StartCommand.Execute();

        var next = await rig.ReadyAsync();
        await Assert.That(next.Text).IsEqualTo("carry on");
        await Assert.That(next.Error).IsEqualTo(StartChanged);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_failed_features_read_reads_as_unreachable_not_too_old() => Run(async rig => {
        rig.Launch.Features = null;
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.DisabledReason).IsEqualTo("Couldn't reach your kcap server");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_restored_draft_keeps_text_typed_since_and_the_sent_prompt() => Run(async rig => {
        rig.Launch.During = _ => rig.Navigate();
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        var chip = Chip("a.png");
        vm.Tray.Restore([chip]);
        await vm.Choices.ChooseHarnessAsync("claude");
        await vm.StartCommand.Execute();
        vm.Text = "a new idea";

        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_start_changed: moved"));

        await Assert.That(vm.Text).IsEqualTo("a new idea\n\ncarry on");
        await Assert.That(vm.Tray.Items.Single()).IsSameReferenceAs(chip);
        await Assert.That(vm.Choices.SelectedVendor).IsEqualTo("claude");
        await Assert.That(vm.Error).IsEqualTo(StartChanged);
    });

    [Test]
    [NotInParallel]
    public Task A_fault_after_dispose_is_logged_not_raised() => Run(async rig => {
        using var capture = ConsoleOutput.StartErrorCapture();
        var vm = await rig.ReadyAsync();
        rig.Launch.During = _ => vm.Dispose();
        rig.Launch.Throw = new InvalidOperationException("hub went away");

        try { await vm.StartCommand.Execute(); } catch (InvalidOperationException) { }

        await Assert.That(capture.GetCapturedError()).Contains("kcap: hand-off start: hub went away");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_trailing_failure_does_not_move_a_user_whose_workspace_filled() => Run(async rig => {
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        await vm.StartCommand.Execute();
        vm.Dispose();
        // The agent's own row filled the open workspace, so the failed-launch close closes nothing.
        rig.CloseClosesNothing = true;

        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_start_changed: moved"));

        await Assert.That(rig.Closed).IsEquivalentTo([LaunchedId]);
        await Assert.That(rig.Reopened).IsEmpty();
        await Assert.That((await rig.ReadyAsync()).Text).IsEqualTo("carry on");
    });

    // ---- review follow-ups ----

    const string SignIn = "Sign in to your kcap server to hand off";
    const string OtherCheckout = "/w/widgets-2";

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_reconnect_reads_the_servers_features_again() => Run(async rig => {
        rig.Launch.Features = FrozenSet.Create("launch/1");
        var vm = await rig.ReadyAsync();
        await Assert.That(vm.DisabledReason).IsEqualTo("Your kcap server doesn't support hand-off yet");

        rig.Launch.Features = FrozenSet.Create("handoff/1");
        rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.Retrying));
        rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.Connected));
        await vm.PendingEvaluationForTesting;

        await Assert.That(vm.DisabledReason).IsNull();
        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsTrue();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Losing_the_server_disables_a_ready_start() => Run(async rig => {
        var vm = await rig.ReadyAsync();
        rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.SignedOut));
        await vm.PendingEvaluationForTesting;

        await Assert.That(vm.DisabledReason).IsEqualTo(SignIn);
        await Assert.That(vm.ProbedStart).IsNull();
        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_unauthorized_context_read_asks_for_a_sign_in() => Run(async rig => {
        rig.Sessions.HandoffContextOutcome = ServerReadOutcome.Unauthorized;
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.DisabledReason).IsEqualTo(SignIn);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_unknown_completeness_reads_as_unconfirmed() => Run(async rig => {
        rig.Ops.Next = Reply(AttachedStart, "SomethingNewer");
        var vm = await rig.ReadyAsync();
        await Assert.That(vm.WorkMissingOrUnconfirmed).IsTrue();

        rig.Ops.Next = Reply(AttachedStart, nameof(HandoffCompleteness.Complete));
        await Assert.That((await rig.ReadyAsync()).WorkMissingOrUnconfirmed).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Unsent_text_and_attachments_come_back_after_navigating_away() => Run(async rig => {
        var vm = await rig.ReadyAsync();
        vm.Text = "not yet";
        var chip = Chip("a.png");
        vm.Tray.AddAll([chip]);
        vm.Dispose();

        var next = await rig.ReadyAsync();

        await Assert.That(next.Text).IsEqualTo("not yet");
        await Assert.That(next.Tray.Items.Single()).IsSameReferenceAs(chip);
        await Assert.That(next.Error).IsNull();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_daemon_on_another_server_is_disabled_with_the_reason() => Run(async rig => {
        rig.AppServerUrl = "https://kcap.example.com";
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.DisabledReason).IsEqualTo(HandoffComposerViewModel.DaemonOnAnotherServer);
        await Assert.That(rig.Ops.Probes).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_daemon_hosting_no_agent_is_disabled_with_the_reason() => Run(async rig => {
        rig.Daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(supportedVendors: []));
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.DisabledReason).IsEqualTo(HomeViewModel.NoHarnessesNotice(null));
        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Edits_made_while_the_launch_is_in_flight_stay() => Run(async rig => {
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        vm.Tray.AddAll([Chip("sent.png")]);
        var later = Chip("later.png");
        rig.Launch.During = _ => {
            rig.Navigate();
            vm.Text = "and then this";
            vm.Tray.AddAll([later]);
        };

        await vm.StartCommand.Execute();

        await Assert.That(vm.Text).IsEqualTo("and then this");
        await Assert.That(vm.Tray.Items.Single()).IsSameReferenceAs(later);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_unauthorized_upload_signs_the_lane_out() => Run(async rig => {
        rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.Connected, Epoch: 4));
        rig.Uploader.Next = UploadOutcome.Unauthorized("401");
        var vm = await rig.ReadyAsync();
        vm.Tray.AddAll([Chip("a.png")]);

        await vm.StartCommand.Execute();
        await vm.PendingEvaluationForTesting;

        await Assert.That(rig.Parked).IsEquivalentTo([4]);
        await Assert.That(vm.DisabledReason).IsEqualTo(SignIn);
        await Assert.That(rig.Launch.Requests).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_unauthorized_launch_signs_the_lane_out() => Run(async rig => {
        rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.Connected, Epoch: 4));
        rig.Launch.Next = new LaunchOutcome(false, null, null, Unauthorized: true);
        var vm = await rig.ReadyAsync();

        await vm.StartCommand.Execute();
        await vm.PendingEvaluationForTesting;

        await Assert.That(rig.Parked).IsEquivalentTo([4]);
        await Assert.That(vm.DisabledReason).IsEqualTo(SignIn);
        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_accepted_launch_with_an_unusable_id_spends_what_it_sent() => Run(async rig => {
        rig.Launch.Next = new LaunchOutcome(true, " ", null);
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        vm.Tray.AddAll([Chip("a.png")]);

        await vm.StartCommand.Execute();

        await Assert.That(vm.Text).IsEqualTo("");
        await Assert.That(vm.Tray.Count).IsEqualTo(0);
        await Assert.That(vm.Error).IsEqualTo(HomeViewModel.UnusableIdMessage);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_source_refusal_reads_the_context_again() => Run(async rig => {
        rig.Launch.Next = new LaunchOutcome(false, null, "handoff_source_unavailable");
        rig.Launch.During = _ => rig.Sessions.HandoffContextOutcome = ServerReadOutcome.Failed;
        var vm = await rig.ReadyAsync();

        await vm.StartCommand.Execute();

        await Assert.That(vm.DisabledReason).IsEqualTo("Couldn't load this session's details from your kcap server");
        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Attachments_withdrawn_during_the_upload_stop_the_launch() => Run(async rig => {
        var upload = new TaskCompletionSource<UploadOutcome>();
        rig.Uploader.Pending = upload;
        var vm = await rig.ReadyAsync();
        vm.Tray.AddAll([Chip("a.png")]);

        var starting = vm.StartCommand.Execute().ToTask();
        await WaitUntilAsync(() => rig.Uploader.Calls.Count == 1, what: "the upload");
        rig.Daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null,
            ["input/1", HandoffWire.Capability, HandoffWire.LocalProbeCapability]));
        upload.SetResult(new UploadOutcome(UploadKind.Uploaded, ["u1"], null));
        await starting;

        await Assert.That(rig.Launch.Requests).IsEmpty();
        await Assert.That(vm.Error).IsEqualTo(HomeViewModel.AttachHintFor(true, false));
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_failure_arriving_during_another_launch_is_taken_back_after_it() => Run(async rig => {
        var vm = await rig.ReadyAsync();
        vm.Text = "first";
        rig.Launch.During = _ => rig.Navigate();
        await vm.StartCommand.Execute();

        const string second = "fedcba9876543210fedcba9876543210";
        rig.Launch.Next = new LaunchOutcome(true, second, null);
        rig.Launch.During = _ => {
            rig.Navigate();
            rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_start_changed: moved"));
        };
        vm.Text = "second";
        await vm.StartCommand.Execute();

        await Assert.That(vm.Text).IsEqualTo("first");
        await Assert.That(vm.Error).IsEqualTo(StartChanged);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_reopened_source_takes_back_a_failure_held_after_its_old_composer_went() => Run(async rig => {
        var upload = new TaskCompletionSource<UploadOutcome>();
        rig.Uploader.Pending = upload;
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        vm.Tray.AddAll([Chip("a.png")]);
        var starting = vm.StartCommand.Execute().ToTask();
        await WaitUntilAsync(() => rig.Uploader.Calls.Count == 1, what: "the upload");
        vm.Dispose();
        var next = await rig.ReadyAsync();

        upload.SetResult(new UploadOutcome(UploadKind.Unreachable, [], "the upload failed"));
        await starting;

        await Assert.That(next.Text).IsEqualTo("carry on");
        await Assert.That(next.Error).IsEqualTo("Couldn’t upload the files. Check your connection and try again.");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Another_checkout_is_probed_after_one_the_daemon_refuses() => Run(async rig => {
        rig.Origins[OtherCheckout] = "https://github.com/acme/widgets.git";
        rig.Candidates.Add(OtherCheckout);
        rig.Ops.Answer = request => request.RepoPath == Checkout
            ? new HandoffProbeReplyDto(HandoffRefusals.RepoNotAllowed, null, null, null, [])
            : Reply(AttachedStart);
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.DisabledReason).IsNull();
        await vm.StartCommand.Execute();
        await Assert.That(rig.Launch.Requests.Single().RepoPath).IsEqualTo(OtherCheckout);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_early_failure_waits_for_a_slow_launch_call() => Run(async rig => {
        rig.Launch.During = _ => {
            rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_start_changed"));
            rig.Time.Advance(TimeSpan.FromMinutes(2));
        };
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        await vm.StartCommand.Execute();

        await Assert.That(vm.Text).IsEqualTo("carry on");
        await Assert.That(vm.Error).IsEqualTo(StartChanged);
        await Assert.That(rig.Directory.Placeholders).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Two_failed_launches_from_one_source_both_come_back() => Run(async rig => {
        const string second = "fedcba9876543210fedcba9876543210";
        var a = Chip("a.png");
        var b = Chip("b.png");
        rig.Drafts.Hold(SessionId, LaunchedId, new HandoffDraft("first", [a], "codex", "", null, null, null, null, null));
        rig.Drafts.Hold(SessionId, second, new HandoffDraft("second", [b], "claude", "", null, null, null, null, null));
        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_start_changed: moved"));
        rig.Failures.OnNext(new LaunchFailure(second, "handoff_start_changed: moved"));

        var vm = await rig.ReadyAsync();

        await Assert.That(vm.Text).IsEqualTo("first\n\nsecond");
        await Assert.That(vm.Tray.Items.ToArray()).IsEquivalentTo([a, b], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(vm.Choices.SelectedVendor).IsEqualTo("claude");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_daemon_change_during_the_upload_stops_the_launch_and_rechecks() => Run(async rig => {
        var upload = new TaskCompletionSource<UploadOutcome>();
        rig.Uploader.Pending = upload;
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        vm.Tray.AddAll([Chip("a.png")]);

        var starting = vm.StartCommand.Execute().ToTask();
        await WaitUntilAsync(() => rig.Uploader.Calls.Count == 1, what: "the upload");
        rig.Daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(supportedVendors: []));
        upload.SetResult(new UploadOutcome(UploadKind.Uploaded, ["u1"], null));
        await starting;
        await vm.PendingEvaluationForTesting;

        await Assert.That(rig.Launch.Requests).IsEmpty();
        await Assert.That(vm.Text).IsEqualTo("carry on");
        await Assert.That(vm.Error).IsEqualTo(HandoffComposerViewModel.ChangedDuringUpload);
        await Assert.That(vm.DisabledReason).IsEqualTo(HomeViewModel.NoHarnessesNotice(null));
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Failed_files_past_the_tray_limit_come_back_after_the_next_launch() => Run(async rig => {
        const string second = "fedcba9876543210fedcba9876543210";
        var first = Enumerable.Range(0, 7).Select(i => Chip($"a{i}.png")).ToArray();
        var later = Enumerable.Range(0, 7).Select(i => Chip($"b{i}.png")).ToArray();
        rig.Drafts.Hold(SessionId, LaunchedId, new HandoffDraft("first", first, "codex", "", null, null, null, null, null));
        rig.Drafts.Hold(SessionId, second, new HandoffDraft("second", later, "codex", "", null, null, null, null, null));
        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "handoff_start_changed: moved"));
        rig.Failures.OnNext(new LaunchFailure(second, "handoff_start_changed: moved"));

        var vm = await rig.ReadyAsync();

        await Assert.That(vm.Tray.Count).IsEqualTo(InputWire.MaxAttachmentsPerPrompt);
        await Assert.That(vm.Error).Contains("4 more files");

        rig.Uploader.Next = new UploadOutcome(UploadKind.Uploaded, ["u1"], null);
        rig.Launch.During = _ => rig.Navigate();
        await vm.StartCommand.Execute();

        await Assert.That(rig.Uploader.Calls.Single().Count).IsEqualTo(InputWire.MaxAttachmentsPerPrompt);
        await Assert.That(vm.Tray.Items.Select(f => f.FileName).ToArray())
            .IsEquivalentTo(later.Skip(3).Select(f => f.FileName), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    });
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_failed_context_read_is_retried() => Run(async rig => {
        rig.Sessions.HandoffContextOutcome = ServerReadOutcome.Failed;
        var vm = await rig.ReadyAsync();
        await Assert.That(vm.DisabledReason).IsEqualTo(HandoffComposerViewModel.ContextUnavailable);

        rig.Sessions.HandoffContextOutcome = ServerReadOutcome.Ok;
        rig.Time.Advance(HandoffComposerViewModel.TransientRetry);
        await WaitUntilAsync(() => vm.DisabledReason is null && vm.ProbedStart is not null, what: "the retried check");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Files_waiting_past_the_tray_limit_keep_a_launch_error() => Run(async rig => {
        var vm = await rig.ReadyAsync();
        vm.Tray.AddAll([.. Enumerable.Range(0, InputWire.MaxAttachmentsPerPrompt).Select(i => Chip($"a{i}.png"))]);
        rig.Drafts.KeepFailed(SessionId, new HandoffDraft("", [Chip("b.png")], "codex", "", null, null, null, null, null));
        rig.Uploader.Next = new UploadOutcome(UploadKind.Unreachable, [], "the upload failed");
        vm.Text = "carry on";

        await vm.StartCommand.Execute();

        await Assert.That(vm.Error).IsEqualTo($"Couldn’t upload the files. Check your connection and try again. 1 more files come back once this message is sent ({AttachmentTray.CapReason})");
    });

    // ---- source choices ----

    static ActivitySessionDto Summary(string? model, string? effort = null, string? permissionMode = null) => new() {
        SessionId = SessionId, Status = "ended", StartedAt = DateTimeOffset.UnixEpoch, Model = model,
        Effort = effort, PermissionMode = permissionMode,
    };

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_source_sessions_model_is_the_default_and_starts_the_hand_off() => Run(async rig => {
        rig.Sessions.Summary = Summary("GPT-5.6");
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.Choices.SelectedModel).IsEqualTo("gpt-5.6");
        await vm.StartCommand.Execute();
        await Assert.That(rig.Launch.Requests.Single().Model).IsEqualTo("gpt-5.6");
    });

    public static IEnumerable<Func<(string Case, string Vendor, string? Model)>> UnusableSources() {
        yield return () => ("unread summary", "codex", null);
        yield return () => ("no recorded model", "codex", "");
        yield return () => ("a model the agent does not list", "codex", "gpt-4");
        yield return () => ("an agent this daemon does not host", "gemini", "gemini-3-pro");
    }

    [Test]
    [MethodDataSource(nameof(UnusableSources))]
    [NotInParallel("AvaloniaSession")]
    public Task A_model_the_agent_does_not_offer_keeps_the_default((string Case, string Vendor, string? Model) source) =>
        Run(async rig => {
            rig.Session = rig.Session with { Vendor = source.Vendor };
            rig.Sessions.Summary = source.Model is null ? null : Summary(source.Model);
            var vm = await rig.ReadyAsync();

            await Assert.That(vm.Choices.SelectedModel).IsEqualTo("");
        });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_source_sessions_effort_and_permission_mode_are_the_defaults_and_start_the_hand_off() => Run(async rig => {
        rig.Session = rig.Session with { Vendor = "claude" };
        rig.Sessions.Summary = Summary(null, "xhigh", "acceptEdits");
        var vm = await rig.ReadyAsync();

        await Assert.That((vm.Choices.SelectedEffort, vm.Choices.SelectedPermissionMode)).IsEqualTo(("xhigh", "acceptEdits"));
        await vm.StartCommand.Execute();
        var launch = rig.Launch.Requests.Single();
        await Assert.That((launch.Effort, launch.PermissionMode)).IsEqualTo(("xhigh", "acceptEdits"));
    });

    public static IEnumerable<Func<(string Case, string Vendor, string? Effort, string? Mode, string? ExpectedEffort, string ExpectedMode)>> SourceSettings() {
        yield return () => ("a server that keeps neither", "claude", null, null, null, HostedHarnessCatalog.DefaultPermissionMode);
        yield return () => ("values the pickers do not offer", "claude", "turbo", "plan", null, HostedHarnessCatalog.DefaultPermissionMode);
        yield return () => ("Claude's own name for manual", "claude", "low", "default", "low", ClaudePermissionModes.Manual);
        yield return () => ("an agent without permission modes", "codex", "high", "bypassPermissions", "high", HostedHarnessCatalog.DefaultPermissionMode);
        yield return () => ("an agent this daemon does not host", "gemini", "high", "acceptEdits", null, HostedHarnessCatalog.DefaultPermissionMode);
    }

    [Test]
    [MethodDataSource(nameof(SourceSettings))]
    [NotInParallel("AvaloniaSession")]
    public Task Only_a_setting_the_agent_offers_replaces_its_default(
            (string Case, string Vendor, string? Effort, string? Mode, string? ExpectedEffort, string ExpectedMode) source) =>
        Run(async rig => {
            rig.Session = rig.Session with { Vendor = source.Vendor };
            rig.Sessions.Summary = Summary(null, source.Effort, source.Mode);
            var vm = await rig.ReadyAsync();

            await Assert.That((vm.Choices.SelectedEffort, vm.Choices.SelectedPermissionMode)).IsEqualTo((source.ExpectedEffort, source.ExpectedMode));
        });

    /// Each chip settles on its own: picking effort and permission mode keeps the source model coming.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Effort_and_permission_mode_picked_while_the_read_is_pending_are_kept() => Run(async rig => {
        rig.Session = rig.Session with { Vendor = "claude" };
        rig.Sessions.Summary = Summary("claude-opus-5", "max", "bypassPermissions");
        rig.Sessions.SummaryGate = new TaskCompletionSource();
        var vm = rig.Build();
        var ready = vm.InitializeAsync(CancellationToken.None);
        await rig.Sessions.SummaryHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.Choices.SelectedEffort = null;
        await vm.Choices.ChoosePermissionModeAsync(ClaudePermissionModes.Auto);
        rig.Sessions.SummaryGate.SetResult();
        await ready;

        await Assert.That((vm.Choices.SelectedEffort, vm.Choices.SelectedPermissionMode)).IsEqualTo(((string?)null, ClaudePermissionModes.Auto));
        await Assert.That(vm.Choices.SelectedModel).IsEqualTo("claude-opus-5");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Another_agent_drops_the_source_model_and_later_checks_never_bring_it_back() => Run(async rig => {
        rig.Sessions.Summary = Summary("gpt-5.6");
        var vm = await rig.ReadyAsync();

        await vm.Choices.ChooseHarnessAsync("claude");
        await vm.Choices.ChooseHarnessAsync("codex");
        rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.Retrying));
        rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.Connected));
        await vm.PendingEvaluationForTesting;

        await Assert.That(vm.Choices.SelectedModel).IsEqualTo("");
        await Assert.That(rig.Sessions.SummaryReads).IsEqualTo(1);
    });

    [Test]
    [Arguments("my-model")]
    [Arguments("")]
    [NotInParallel("AvaloniaSession")]
    public Task A_model_picked_while_the_read_is_pending_is_kept(string picked) => Run(async rig => {
        rig.Sessions.Summary = Summary("gpt-5.6");
        rig.Sessions.SummaryGate = new TaskCompletionSource();
        var vm = rig.Build();
        var ready = vm.InitializeAsync(CancellationToken.None);
        await rig.Sessions.SummaryHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.Choices.SelectedModel = picked;
        rig.Sessions.SummaryGate.SetResult();
        await ready;

        await Assert.That(vm.Choices.SelectedModel).IsEqualTo(picked);
    });

    /// The first check is cancelled while its read is in flight; the check that replaces it seeds from that read.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_recheck_during_the_read_reads_once_and_still_seeds() => Run(async rig => {
        rig.Sessions.Summary = Summary("gpt-5.6");
        rig.Sessions.SummaryGate = new TaskCompletionSource();
        var vm = rig.Build();
        var first = vm.InitializeAsync(CancellationToken.None);
        await rig.Sessions.SummaryHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.UpdateSource(rig.Session with { Title = "Renamed" });
        rig.Sessions.SummaryGate.SetResult();
        await first;
        await vm.PendingEvaluationForTesting;

        await Assert.That(vm.Choices.SelectedModel).IsEqualTo("gpt-5.6");
        await Assert.That(rig.Sessions.SummaryReads).IsEqualTo(1);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_returned_draft_outranks_the_source_choices() => Run(async rig => {
        rig.Sessions.Summary = Summary("gpt-5.6", "max");
        rig.Drafts.KeepFailed(SessionId, new HandoffDraft("carry on", [], "codex", "", "low",
            HostedHarnessCatalog.DefaultPermissionMode, null, null, null));
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.Choices.SelectedModel).IsEqualTo("");
        await Assert.That(vm.Choices.SelectedEffort).IsEqualTo("low");
    });

    // ---- account ----

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Without_an_accounts_stream_the_strip_offers_no_account() => Run(async rig => {
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.Choices.AccountSection).IsFalse();
        await vm.StartCommand.Execute();
        await Assert.That(rig.Launch.Requests.Single().AccountId).IsNull();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_picked_account_is_what_the_hand_off_launches_on() => Run(async rig => {
        rig.UseAccounts();
        rig.Accounts.OnNext(AccountsSnapshot(Home, Work));
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.Choices.AccountSection).IsTrue();
        await Assert.That(vm.Choices.AccountRows.Select(r => r.Row.Id).ToArray()).Contains("a2");
        await vm.Choices.PickAccountAsync("a2");
        await Assert.That(vm.Choices.SelectedAccountLabel).IsEqualTo("work");

        await vm.StartCommand.Execute();

        await Assert.That(rig.Launch.Requests.Single().AccountId).IsEqualTo("a2");
    });

    /// Start waits for the choice: launching before the snapshot would run under a default nobody chose.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Start_waits_for_the_accounts_to_load() => Run(async rig => {
        rig.UseAccounts();
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.Choices.AccountPendingText).IsEqualTo("Loading accounts…");
        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsFalse();

        rig.Accounts.OnNext(AccountsSnapshot(Home, Work));

        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsTrue();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_account_picked_for_a_checkout_is_offered_again_by_the_next_composer() => RunOnUi(async rig => {
        using var tmp = new TempDir();
        rig.Memory = new AppStateStore(tmp.PathTo("app-state.json"));
        rig.UseAccounts();
        rig.Accounts.OnNext(AccountsSnapshot(Home, Work));
        var first = await rig.ReadyAsync();
        await first.Choices.PickAccountAsync("a2");
        first.Dispose();

        var second = rig.Build();
        await second.InitializeAsync(CancellationToken.None);
        await second.Choices.WhenAnyValue(x => x.SelectedAccountLabel).Where(l => l is not null).FirstAsync().Timeout(TimeSpan.FromSeconds(5));

        await Assert.That(second.Choices.SelectedAccountLabel).IsEqualTo("work");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_account_the_daemon_stops_listing_is_refused_by_name_and_nothing_launches() => Run(async rig => {
        rig.UseAccounts();
        rig.Accounts.OnNext(AccountsSnapshot(Home, Work));
        var vm = await rig.ReadyAsync();
        await vm.Choices.PickAccountAsync("a2");

        rig.Accounts.OnNext(AccountsSnapshot(Home));
        await vm.StartCommand.Execute();

        await Assert.That(rig.Launch.Requests).IsEmpty();
        await Assert.That(vm.Error).IsEqualTo("work is not available on this machine. Use the default account or pick another.");

        await vm.Choices.PickAccountAsync(null);

        await Assert.That(vm.Error).IsNull();
    });

    /// The draft is taken after origin answers, so an account gone by then must still refuse, not fall back to the default.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_account_that_goes_while_origin_answers_is_refused() => Run(async rig => {
        rig.UseAccounts();
        rig.Accounts.OnNext(AccountsSnapshot(Home, Work));
        var vm = await rig.ReadyAsync();
        await vm.Choices.PickAccountAsync("a2");
        rig.Ops.Answer = request => {
            if (!request.LocalOnly) rig.Accounts.OnNext(AccountsSnapshot(Home));
            return Reply(AttachedStart);
        };

        await vm.StartCommand.Execute();

        await Assert.That(rig.Launch.Requests).IsEmpty();
        await Assert.That(vm.Error).IsEqualTo("work is not available on this machine. Use the default account or pick another.");
    });

    static async Task<AppStateStore> RememberedAsync(TempDir tmp, string accountId, string checkout = Checkout) {
        var store = new AppStateStore(tmp.PathTo("app-state.json"));
        await store.UpdateAsync(s => s with {
            AccountByRepo = new Dictionary<string, string> { [AccountMemory.KeyFor("host-1", "claude", checkout, remote: false)] = accountId },
        });
        return store;
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_returned_draft_sent_on_the_default_account_keeps_it_over_a_remembered_one() => RunOnUi(async rig => {
        using var tmp = new TempDir();
        rig.Memory = await RememberedAsync(tmp, "a2");
        rig.UseAccounts();
        rig.Accounts.OnNext(AccountsSnapshot(Home, Work));
        rig.Drafts.KeepFailed(SessionId, new HandoffDraft("again", [], "claude", "", null, null, null, new HandoffAccountChoice(null), null));
        var vm = await rig.ReadyAsync();

        await vm.StartCommand.Execute();

        await Assert.That(rig.Launch.Requests.Single().AccountId).IsNull();
    });

    /// The draft comes back before the checkout is found, and finding it must not swap the account for the one remembered there.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_returned_draft_keeps_its_account_once_the_checkout_is_found() => RunOnUi(async rig => {
        using var tmp = new TempDir();
        rig.Memory = await RememberedAsync(tmp, "a1");
        rig.UseAccounts();
        rig.Session = rig.Session with { Cwd = "/elsewhere/widgets" };
        rig.Candidates.Add(Checkout);
        rig.Accounts.OnNext(AccountsSnapshot(Home, Work));
        rig.Drafts.KeepFailed(SessionId, new HandoffDraft("again", [], "claude", "", null, null, null, new HandoffAccountChoice("a2"), null));
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.ProbedStart).IsNotNull();
        await vm.StartCommand.Execute();

        await Assert.That(rig.Launch.Requests.Single().AccountId).IsEqualTo("a2");
    });

    /// The draft can come back before the accounts do; its account is still loading then, not unavailable.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_returned_draft_waits_for_the_accounts_before_judging_its_account() => Run(async rig => {
        rig.UseAccounts();
        rig.Drafts.KeepFailed(SessionId, new HandoffDraft("again", [], "claude", "", null, null, null, new HandoffAccountChoice("a2"), null));
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.Choices.AccountPendingText).IsEqualTo("Loading accounts…");
        await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsFalse();

        rig.Accounts.OnNext(AccountsSnapshot(Home, Work));
        await vm.StartCommand.Execute();

        await Assert.That(rig.Launch.Requests.Single().AccountId).IsEqualTo("a2");
    });

    /// A pick made while the session's own folder stands in for the checkout holds once the checkout is found.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_account_picked_before_the_checkout_is_found_is_kept_for_it() => RunOnUi(async rig => {
        using var tmp = new TempDir();
        rig.Memory = await RememberedAsync(tmp, "a1");
        rig.UseAccounts();
        rig.Session = rig.Session with { Cwd = "/elsewhere/widgets" };
        rig.Candidates.Add(Checkout);
        rig.Accounts.OnNext(AccountsSnapshot(Home, Work));
        var vm = rig.Build();
        await vm.Choices.PickAccountAsync("a2");

        await vm.InitializeAsync(CancellationToken.None);
        await Assert.That(vm.ProbedStart).IsNotNull();
        await vm.StartCommand.Execute();

        await Assert.That(rig.Launch.Requests.Single().AccountId).IsEqualTo("a2");
        var stored = await rig.Memory.LoadAsync();
        await Assert.That(AccountMemory.Lookup(stored.AccountByRepo, "host-1", "claude", Checkout, remote: false)).IsEqualTo("a2");
    });

    /// Origin can pass over the strip's checkout for a sibling with another remembered account; nothing launches on it unseen.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_account_the_origin_answer_changes_is_shown_rather_than_launched() => RunOnUi(async rig => {
        const string sibling = "/w/widgets-2";
        using var tmp = new TempDir();
        rig.Memory = await RememberedAsync(tmp, "a2", sibling);
        rig.UseAccounts();
        rig.Daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null,
            ["input/1", "input/2", HandoffWire.Capability, AccountsService.Capability]));
        rig.Origins[sibling] = rig.Origins[Checkout];
        rig.Candidates.Add(sibling);
        rig.Ops.Answer = request => request.RepoPath == sibling
            ? Reply(AttachedStart)
            : new HandoffProbeReplyDto(HandoffRefusals.RepoNotAllowed, null, null, null, null);
        rig.Accounts.OnNext(AccountsSnapshot(Home, Work));
        var vm = await rig.ReadyAsync();
        // The memory can still be loading, so wait on the flag Start gates on: the text clears first.
        await vm.ChoicesForTesting.WhenAnyValue(x => x.AccountPending).Where(p => !p).FirstAsync().Timeout(TimeSpan.FromSeconds(5));
        await Assert.That(vm.Choices.SelectedAccountLabel).IsNull();

        await vm.StartCommand.Execute();

        await Assert.That(rig.Launch.Requests).IsEmpty();
        await Assert.That(vm.Error).IsEqualTo(HandoffComposerViewModel.AccountMoved);
        await Assert.That(vm.Choices.SelectedAccountLabel).IsEqualTo("work");

        await vm.StartCommand.Execute();

        await Assert.That(rig.Launch.Requests.Single().AccountId).IsEqualTo("a2");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_model_the_picked_account_does_not_offer_is_cleared() => Run(async rig => {
        rig.UseAccounts();
        rig.Daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(
            supportedVendors: ["claude"],
            vendorModels: new() { ["claude"] = [new("opus", "Opus"), new("sonnet", "Sonnet")] },
            vendorModelsByAccount: new() { ["a2"] = [new("sonnet", "Sonnet")] }));
        rig.Accounts.OnNext(AccountsSnapshot(Home, Work));
        var vm = await rig.ReadyAsync();
        vm.Choices.SelectedModel = "opus";

        await vm.Choices.PickAccountAsync("a2");

        await Assert.That(vm.Choices.SelectedModel).IsEqualTo("");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_effort_the_picked_model_does_not_take_is_dropped() => Run(async rig => {
        rig.Daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(
            vendorModels: new() { ["claude"] = [new("opus", "Opus", ["low", "high"])] }));
        var vm = await rig.ReadyAsync();
        await vm.Choices.ChooseHarnessAsync("claude");
        vm.Choices.SelectedEffort = "max";

        vm.Choices.SelectedModel = "opus";

        await Assert.That(vm.Choices.SelectedEffort).IsNull();
    });

    // ---- resume ----

    const string Machine = "machine-1";
    const string Store = "/Users/me/.codex";

    static void OfferResume(Rig rig) {
        rig.Session = rig.Session with { Recording = new RepoSessionRecordingDto { MachineId = Machine, ConfigDir = Store, AccountId = "acct-1" } };
        rig.MachineId = Machine;
        rig.Launch.Features = FrozenSet.Create(HandoffWire.Capability, ResumeInPlaceWire.Capability);
        rig.Daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null,
            ["input/1", "input/2", HandoffWire.Capability, HandoffWire.LocalProbeCapability, ResumeInPlaceWire.Capability]));
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Resume_is_offered_for_my_session_recorded_here_with_the_strip_closed() => Run(async rig => {
        OfferResume(rig);
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.ResumeOffered).IsTrue();
        await Assert.That((vm.ResumeVisible, vm.IsStripOpen, vm.StartVisible)).IsEqualTo((true, false, false));
        await Assert.That(rig.Ops.ResumeProbes.Single()).IsEqualTo(new ResumeProbeRequestDto(SessionId, "codex", Checkout, "acct-1", Store));
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments("other-machine")]
    [Arguments("no-recording")]
    [Arguments("unknown-store")]
    [Arguments("active")]
    [Arguments("old-server")]
    [Arguments("old-daemon")]
    [Arguments("daemon-refuses")]
    [Arguments("daemon-silent")]
    [Arguments("resume-failed-before")]
    public Task Resume_is_not_offered_where_it_cannot_work(string gap) => Run(async rig => {
        OfferResume(rig);
        switch (gap) {
            case "other-machine": rig.MachineId = "machine-2"; break;
            case "no-recording": rig.Session = rig.Session with { Recording = null }; break;
            case "unknown-store": rig.Session = rig.Session with { Recording = rig.Session.Recording! with { ConfigDir = null } }; break;
            case "active": rig.Session = rig.Session with { Status = "active" }; break;
            case "old-server": rig.Launch.Features = FrozenSet.Create(HandoffWire.Capability); break;
            case "old-daemon":
                rig.Daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null,
                    ["input/1", "input/2", HandoffWire.Capability, HandoffWire.LocalProbeCapability]));
                break;
            case "daemon-refuses": rig.Ops.ResumeNext = new(ResumeInPlaceRefusals.DirectoryMissing); break;
            case "daemon-silent": rig.Ops.ResumeNext = null; break;
            case "resume-failed-before": rig.Drafts.MarkResumeFailed(SessionId); break;
        }
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.ResumeOffered).IsFalse();
        await Assert.That((vm.ResumeVisible, vm.IsStripOpen)).IsEqualTo((false, true));
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Hand_off_opens_the_strip_hides_resume_and_cancel_closes_it() => Run(async rig => {
        OfferResume(rig);
        var vm = await rig.ReadyAsync();

        vm.OpenStripCommand.Execute().Subscribe();
        await Assert.That((vm.IsStripOpen, vm.ResumeVisible, vm.CanCloseStrip, vm.StartVisible)).IsEqualTo((true, false, true, true));

        vm.CloseStripCommand.Execute().Subscribe();
        await Assert.That((vm.IsStripOpen, vm.ResumeVisible, vm.CanCloseStrip)).IsEqualTo((false, true, false));
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Resume_sends_the_source_and_its_directory_under_the_sessions_vendor() => Run(async rig => {
        OfferResume(rig);
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";

        await vm.ResumeCommand.Execute().ToTask();

        var request = rig.Launch.Requests.Single();
        await Assert.That((request.Resume, request.RepoPath, request.Vendor, request.Prompt, request.Handoff))
            .IsEqualTo((new ResumeLaunchPayload(SessionId, Checkout), Checkout, "codex", "carry on", (HandoffLaunchStart?)null));
        await Assert.That((vm.Text, vm.IsResuming, vm.Progress)).IsEqualTo(("", true, HandoffComposerViewModel.Resuming));
        await Assert.That(rig.Opened).IsEmpty();
        await Assert.That(rig.Directory.Placeholders).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_resume_failure_keeps_the_text_says_why_and_opens_the_strip() => Run(async rig => {
        OfferResume(rig);
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        await vm.ResumeCommand.Execute().ToTask();

        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "resume_failed: acp_binding_unavailable"));
        await vm.PendingEvaluationForTesting;

        await Assert.That(vm.Text).IsEqualTo("carry on");
        await Assert.That(vm.Error).IsEqualTo(
            "Couldn't resume this session here (the agent couldn't pick it up). Hand off starts a new session with its context.");
        await Assert.That((vm.ResumeOffered, vm.IsStripOpen, vm.IsResuming)).IsEqualTo((false, true, false));
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_failure_after_the_view_rebound_reaches_the_sources_next_composer() => Run(async rig => {
        OfferResume(rig);
        var first = await rig.ReadyAsync();
        first.Text = "carry on";
        await first.ResumeCommand.Execute().ToTask();
        // The daemon's row for the session replaced the server's, so this composer went away.
        first.Dispose();

        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "Process exited before establishing a session"));
        var next = await rig.ReadyAsync();

        await Assert.That(next.Text).IsEqualTo("carry on");
        await Assert.That(next.Error!).StartsWith("Couldn't resume this session here");
        await Assert.That((next.ResumeOffered, next.IsStripOpen)).IsEqualTo((false, true));
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_immediate_refusal_falls_back_too() => Run(async rig => {
        OfferResume(rig);
        rig.Launch.Next = new(false, null, "resume_directory_missing: The session's directory is gone.");
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";

        await vm.ResumeCommand.Execute().ToTask();
        await vm.PendingEvaluationForTesting;

        await Assert.That(vm.Text).IsEqualTo("carry on");
        await Assert.That(vm.Error).IsEqualTo(
            "Couldn't resume this session here (its directory is gone). Hand off starts a new session with its context.");
        await Assert.That((vm.ResumeOffered, vm.IsStripOpen)).IsEqualTo((false, true));
    });

    /// <summary>A session still running, or one another resume or hand-off holds, can be resumed once that is over,
    /// as when Resume is sent while a stop is still ending the session's agent.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments("resume_source_active: The session is active again.", "it's still active")]
    [Arguments("An unexpected error occurred invoking 'RequestLaunchAgentV2' on the server. HubException: resume_source_active: The session is active again.", "it's still active")]
    [Arguments("resume_source_reserved: The session is being resumed.", "it's being resumed or handed off elsewhere")]
    public Task A_refusal_that_holds_only_for_now_keeps_resume_offered(string refusal, string why) => Run(async rig => {
        OfferResume(rig);
        rig.Launch.Next = new(false, null, refusal);
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";

        await vm.ResumeCommand.Execute().ToTask();
        await vm.PendingEvaluationForTesting;

        await Assert.That(vm.Text).IsEqualTo("carry on");
        await Assert.That(vm.Error).IsEqualTo($"Couldn't resume this session yet ({why}). Try again in a moment.");
        await Assert.That((vm.ResumeOffered, vm.IsStripOpen)).IsEqualTo((true, false));
        await Assert.That(rig.Drafts.ResumeFailed(SessionId)).IsFalse();
    });

    /// <summary>The daemon refuses a launch it was sent through the server as a failure of the launched agent.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_still_active_failure_after_the_launch_keeps_resume_offered() => Run(async rig => {
        OfferResume(rig);
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        await vm.ResumeCommand.Execute().ToTask();

        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "resume_source_active"));
        await vm.PendingEvaluationForTesting;

        await Assert.That(vm.Text).IsEqualTo("carry on");
        await Assert.That(vm.Error).IsEqualTo("Couldn't resume this session yet (it's still active). Try again in a moment.");
        await Assert.That((vm.ResumeOffered, vm.IsResuming)).IsEqualTo((true, false));
        await Assert.That(rig.Drafts.ResumeFailed(SessionId)).IsFalse();
    });

    /// <summary>A resume whose hold expired before its agent showed up hides Resume; a refusal that holds only for now,
    /// arriving after that, settles that nothing started and brings Resume back to the open composer.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_late_still_active_refusal_brings_resume_back_to_the_open_composer() => Run(async rig => {
        OfferResume(rig);
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        await vm.ResumeCommand.Execute().ToTask();

        rig.Time.Advance(TimeSpan.FromMinutes(10));
        await WaitUntilAsync(() => vm is { ResumeOffered: false, Text: "carry on" }, what: "the expired resume returning its draft");

        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "resume_source_active"));

        await WaitUntilAsync(() => vm.ResumeOffered, what: "the late refusal bringing Resume back");
    });

    /// <summary>A hub refusal reaches the app behind SignalR's own lead, and is worded and remembered all the same.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_refusal_behind_the_hub_lead_is_worded_and_remembered() => Run(async rig => {
        OfferResume(rig);
        rig.Launch.Next = new(false, null,
            "An unexpected error occurred invoking 'RequestLaunchAgentV2' on the server. HubException: resume_not_resumable: The session cannot be resumed.");
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";

        await vm.ResumeCommand.Execute().ToTask();
        await vm.PendingEvaluationForTesting;

        await Assert.That(vm.Error).IsEqualTo(
            "Couldn't resume this session here (what it ran under isn't available here). Hand off starts a new session with its context.");
        await Assert.That(rig.Drafts.ResumeFailed(SessionId)).IsTrue();
    });

    /// <summary>An earlier launch's failure that lands while a resume is being sent is taken back once it returns.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_earlier_failed_draft_is_restored_after_a_resume_launch() => Run(async rig => {
        OfferResume(rig);
        rig.Launch.During = _ => rig.Drafts.KeepFailed(SessionId, new HandoffDraft("earlier", [], "codex", "", null, null, null, null, null));
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";

        await vm.ResumeCommand.Execute().ToTask();
        await vm.PendingEvaluationForTesting;

        await Assert.That(vm.Text).IsEqualTo("earlier");
    });

    /// <summary>The daemon's owner declining the resume is an attempt that failed: Resume gives way to the hand-off.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_owner_declining_the_resume_rules_it_out() => Run(async rig => {
        OfferResume(rig);
        rig.Launch.Next = new(false, null, "launch_denied_by_owner: The daemon's owner declined this launch.");
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";

        await vm.ResumeCommand.Execute().ToTask();
        await vm.PendingEvaluationForTesting;

        await Assert.That(rig.Drafts.ResumeFailed(SessionId)).IsTrue();
    });

    /// <summary>Nothing was tried when the launch never reached the server or needed a sign-in, so Resume stays.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments("unauthorized")]
    [Arguments("not-connected")]
    public Task A_launch_that_never_reached_a_resume_keeps_it_offered(string failure) => Run(async rig => {
        OfferResume(rig);
        rig.Launch.Next = failure == "unauthorized"
            ? new(false, null, "Not signed in to the server.", Unauthorized: true)
            : new(false, null, "Not connected to the server.");
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";

        await vm.ResumeCommand.Execute().ToTask();
        await vm.PendingEvaluationForTesting;

        await Assert.That(vm.Text).IsEqualTo("carry on");
        await Assert.That(rig.Drafts.ResumeFailed(SessionId)).IsFalse();
    });

    /// <summary>A probe the daemon did not answer is asked again later, as a failed hand-off probe is.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_resume_probe_with_no_answer_is_retried() => Run(async rig => {
        OfferResume(rig);
        rig.Ops.ResumeNext = null;
        var vm = await rig.ReadyAsync();
        await Assert.That(vm.ResumeOffered).IsFalse();

        rig.Ops.ResumeNext = new(null);
        rig.Time.Advance(HandoffComposerViewModel.TransientRetry);

        await WaitUntilAsync(() => vm.ResumeOffered, what: "the retried resume probe");
    });

    /// <summary>A refusal that holds only while the session still runs, such as while a stop ends its agent, is asked
    /// again later: nothing else re-checks once the stop settles.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(ResumeInPlaceRefusals.SourceActive)]
    [Arguments("resume_source_reserved")]
    public Task A_resume_probe_refused_only_for_now_is_retried(string refusal) => Run(async rig => {
        OfferResume(rig);
        rig.Ops.ResumeNext = new(refusal);
        var vm = await rig.ReadyAsync();
        await Assert.That(vm.ResumeOffered).IsFalse();

        rig.Ops.ResumeNext = new(null);
        rig.Time.Advance(HandoffComposerViewModel.TransientRetry);

        await WaitUntilAsync(() => vm.ResumeOffered, what: "the retried resume probe");
    });

    /// <summary>A server out of reach says nothing about Resume: the composer keeps it, disabled and saying why, rather
    /// than turning into a new session's form, and Resume works again once the server is back.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_server_lapse_keeps_resume_shown_and_disabled_until_the_server_is_back() => Run(async rig => {
        OfferResume(rig);
        var vm = await rig.ReadyAsync();
        var placeholder = vm.Placeholder;
        await Assert.That(await vm.ResumeCommand.CanExecute.FirstAsync()).IsTrue();

        rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.Retrying));
        await vm.PendingEvaluationForTesting;

        await Assert.That((vm.ResumeVisible, vm.IsStripOpen, vm.StartVisible)).IsEqualTo((true, false, false));
        await Assert.That(vm.Placeholder).IsEqualTo(placeholder);
        await Assert.That(vm.StripNotice).IsEqualTo(HandoffComposerViewModel.ServerUnreachable);
        await Assert.That(await vm.ResumeCommand.CanExecute.FirstAsync()).IsFalse();

        rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.Connected));
        await vm.PendingEvaluationForTesting;

        await Assert.That((vm.ResumeVisible, vm.IsStripOpen)).IsEqualTo((true, false));
        await Assert.That(vm.StripNotice).IsNull();
        await Assert.That(await vm.ResumeCommand.CanExecute.FirstAsync()).IsTrue();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Resume_with_files_staged_asks_for_a_hand_off_instead() => Run(async rig => {
        OfferResume(rig);
        var vm = await rig.ReadyAsync();
        vm.Tray.AddAll([Chip("a.png")]);

        await vm.ResumeCommand.Execute().ToTask();

        await Assert.That(rig.Launch.Requests).IsEmpty();
        await Assert.That(vm.Error).IsEqualTo(HandoffComposerViewModel.ResumeSendsTextOnly);
    });
}
