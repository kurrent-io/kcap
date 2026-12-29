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
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// Every test runs inside AvaloniaSession.WithImmediateRxScheduler, the process-global scheduler
/// HomeViewModelTests pins, so each carries [NotInParallel("AvaloniaSession")].
public class HandoffComposerViewModelTests {
    const string SessionId = "s1";
    const string Checkout = "/w/widgets";
    const string LaunchedId = FakeHandoffLaunchClient.LaunchedId;

    static readonly HandoffLaunchStart AttachedStart = FakeHandoffProbeOps.AttachedStart;

    const string StartChanged = "The branch changed after it was checked, so nothing was started. Send again.";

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
        /// The app's server, which FakeDaemonClientService.Snap's daemon is connected to by default.
        public string? AppServerUrl = "http://localhost:9999";
        /// This app's machine id; a session recorded under it can be resumed here.
        public string? MachineId;
        /// The local daemon's accounts; null until a test offers them.
        public BehaviorSubject<AccountsSnapshotDto?> Accounts { get; } = new(null);
        bool OffersAccounts;
        public AppStateStore? Memory;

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
        void Close(string id) {
            Closed.Add(id);
            if (Current != id) return;
            Current = null;
            Generation++;
        }

        Task<bool> Reopen(string sessionId, PinPresentation presentation) {
            Reopened.Add(sessionId);
            Current = sessionId;
            Generation++;
            return Task.FromResult(true);
        }

        public HandoffComposerViewModel Build() {
            var vm = new HandoffComposerViewModel(
                Session, Daemon, Launch, Sessions, Ops,
                new LocalCheckoutFinder(new RepoIdentityResolver(root => Origins.GetValueOrDefault(root)), mainRoot: p => p),
                _ => Task.FromResult<IReadOnlyList<string>>([]),
                Drafts, Lane, Uploader, Directory,
                () => Generation, Open,
                Close, Reopen, Notifier, AppServerUrl, time: Time, localMachineId: () => MachineId,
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

    /// Whether Send can run once there is something to send.
    static async Task<bool> CanSendAsync(HandoffComposerViewModel vm) {
        if (vm.Text.Length == 0) vm.Text = "carry on";
        return await vm.SendCommand.CanExecute.FirstAsync();
    }

    static AccountViewDto Account(string id, string label) => new(id, "claude", "/u/." + label, "/u/." + label, label, "recording");

    static AccountsSnapshotDto AccountsSnapshot(params AccountViewDto[] accounts) =>
        new("host-1", 1, accounts, [new("claude", "/u/.claude", "/u/.claude")]);

    static readonly AccountViewDto Home = Account("a1", "home");
    static readonly AccountViewDto Work = Account("a2", "work");

    static StagedAttachment Chip(string name) => new(name, "image/png", new byte[] { 1, 2, 3 });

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

    // ---- probe ----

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

    // ---- origin ----

    const string MovedSha = "1234567890abcdef1234567890abcdef12345678";

    /// One Send launches from origin's answer even when origin moved on from the start this machine named.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_start_origin_has_moved_launches_from_origin_on_the_first_start() => Run(async rig => {
        var moved = AttachedStart with { StartSha = MovedSha };
        rig.Ops.Answer = request => FakeHandoffProbeOps.Reply(request.LocalOnly ? AttachedStart : moved);
        var vm = await rig.ReadyAsync();

        await vm.SendCommand.Execute();

        await Assert.That(vm.Error).IsNull();
        await Assert.That(vm.ProbedStart).IsEqualTo(moved);
        await Assert.That(rig.Launch.Requests.Single().Handoff!.StartSha).IsEqualTo(MovedSha);
        await Assert.That(rig.Ops.Probes.Count(p => !p.LocalOnly)).IsEqualTo(1);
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

    // ---- launch ----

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
        await vm.SendCommand.Execute();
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

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_failed_features_read_reads_as_unreachable_not_too_old() => Run(async rig => {
        rig.Launch.Features = null;
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.DisabledReason).IsEqualTo("Couldn't reach your kcap server");
    });

    // ---- review follow-ups ----

    const string SignIn = "Sign in to your kcap server to continue this session";

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_unauthorized_context_read_asks_for_a_sign_in() => Run(async rig => {
        rig.Sessions.HandoffContextOutcome = ServerReadOutcome.Unauthorized;
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.DisabledReason).IsEqualTo(SignIn);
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
    public Task A_failed_context_read_is_retried() => Run(async rig => {
        rig.Sessions.HandoffContextOutcome = ServerReadOutcome.Failed;
        var vm = await rig.ReadyAsync();
        await Assert.That(vm.DisabledReason).IsEqualTo(HandoffComposerViewModel.ContextUnavailable);

        rig.Sessions.HandoffContextOutcome = ServerReadOutcome.Ok;
        rig.Time.Advance(HandoffComposerViewModel.TransientRetry);
        await WaitUntilAsync(() => vm.DisabledReason is null && vm.ProbedStart is not null, what: "the retried check");
    });

    // ---- source choices ----

    static ActivitySessionDto Summary(string? model, string? effort = null, string? permissionMode = null) => new() {
        SessionId = SessionId, Status = "ended", StartedAt = DateTimeOffset.UnixEpoch, Model = model,
        Effort = effort, PermissionMode = permissionMode,
    };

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
    public Task A_picked_account_is_what_the_hand_off_launches_on() => Run(async rig => {
        rig.UseAccounts();
        rig.Accounts.OnNext(AccountsSnapshot(Home, Work));
        var vm = await rig.ReadyAsync();

        await Assert.That(vm.Choices.AccountSection).IsTrue();
        await Assert.That(vm.Choices.AccountRows.Select(r => r.Row.Id).ToArray()).Contains("a2");
        await vm.Choices.PickAccountAsync("a2");
        await Assert.That(vm.Choices.SelectedAccountLabel).IsEqualTo("work");

        await vm.SendCommand.Execute();

        await Assert.That(rig.Launch.Requests.Single().AccountId).IsEqualTo("a2");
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
    [Arguments("other-machine")]
    [Arguments("no-recording")]
    [Arguments("unknown-store")]
    [Arguments("active")]
    [Arguments("old-server")]
    [Arguments("old-daemon")]
    [Arguments("daemon-refuses")]
    [Arguments("resume-failed-before")]
    public Task Send_hands_off_where_a_resume_cannot_work(string gap) => Run(async rig => {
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
            case "resume-failed-before": rig.Drafts.MarkResumeFailed(SessionId); break;
        }
        var vm = await rig.ReadyAsync();

        await Assert.That((vm.ResumesSession, vm.ShowsChoices)).IsEqualTo((false, true));

        await vm.SendCommand.Execute();

        var request = rig.Launch.Requests.Single();
        await Assert.That(request.Resume).IsNull();
        await Assert.That(request.Handoff).IsEqualTo(AttachedStart with { SourceSessionId = SessionId });
    });

    /// <summary>A resume that may still work holds Send, so a message sent while a stop settles never lands in a new
    /// session instead.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(null, HandoffComposerViewModel.ProbeFailed)]
    [Arguments(ResumeInPlaceRefusals.SourceActive, HandoffComposerViewModel.StillActive)]
    [Arguments("resume_source_reserved", HandoffComposerViewModel.ContinuedElsewhere)]
    public Task Send_waits_while_a_resume_may_still_work(string? refusal, string reason) => Run(async rig => {
        OfferResume(rig);
        rig.Ops.ResumeNext = refusal is null ? null : new(refusal);
        var vm = await rig.ReadyAsync();

        await Assert.That(await CanSendAsync(vm)).IsFalse();
        await Assert.That((vm.Notice, vm.ShowsChoices)).IsEqualTo((reason, false));
    });

    /// <summary>An offer already made does not outlive the session starting again: Send holds with and without files,
    /// which would otherwise start a second session beside the running one.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(ResumeInPlaceRefusals.SourceActive, HandoffComposerViewModel.StillActive)]
    [Arguments("resume_source_reserved", HandoffComposerViewModel.ContinuedElsewhere)]
    public Task Send_waits_once_an_offered_session_is_taken_up_again(string refusal, string reason) => Run(async rig => {
        OfferResume(rig);
        var vm = await rig.ReadyAsync();
        await Assert.That(await CanSendAsync(vm)).IsTrue();

        rig.Ops.ResumeNext = new(refusal);
        await ReconnectAsync(rig, vm);

        await Assert.That((await CanSendAsync(vm), vm.Notice)).IsEqualTo((false, reason));

        vm.Tray.AddAll([Chip("a.png")]);

        await Assert.That((await CanSendAsync(vm), vm.Notice)).IsEqualTo((false, reason));
    });

    /// <summary>The composer's own resume is what makes the session active, so it is not reported as a problem.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_resume_under_way_does_not_say_the_session_is_still_active() => Run(async rig => {
        OfferResume(rig);
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        await vm.SendCommand.Execute().ToTask();

        rig.Ops.ResumeNext = new(ResumeInPlaceRefusals.SourceActive);
        await ReconnectAsync(rig, vm);

        await Assert.That((vm.Notice, vm.Progress)).IsEqualTo((null, HandoffComposerViewModel.Starting));
    });

    static Task ReconnectAsync(Rig rig, HandoffComposerViewModel vm) {
        rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.Retrying));
        rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.Connected));
        return vm.PendingEvaluationForTesting;
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_resume_failure_keeps_the_text_says_why_and_the_next_send_hands_off() => Run(async rig => {
        OfferResume(rig);
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";
        await vm.SendCommand.Execute().ToTask();

        rig.Failures.OnNext(new LaunchFailure(LaunchedId, "resume_failed: acp_binding_unavailable"));
        await vm.PendingEvaluationForTesting;

        await Assert.That(vm.Text).IsEqualTo("carry on");
        await Assert.That(vm.Error).IsEqualTo(
            "Couldn't resume this session here (the agent couldn't pick it up). Send again to continue in a new session.");
        await Assert.That((vm.ResumesSession, vm.ShowsChoices, vm.IsResuming)).IsEqualTo((false, true, false));

        await vm.SendCommand.Execute().ToTask();

        await Assert.That(rig.Launch.Requests[^1].Resume).IsNull();
        await Assert.That(rig.Launch.Requests[^1].Handoff!.SourceSessionId).IsEqualTo(SessionId);
    });

    /// <summary>A full daemon would refuse a new session too, so the refusal names it and Send keeps resuming, whether the
    /// server turns the launch away or the daemon does after the server accepted it.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(false,
        "An unexpected error occurred invoking 'RequestLaunchAgentV2' on the server. HubException: Daemon 'w1am' is full (5 of 5 in use). Stop an agent or wait for one to finish.",
        "w1am is already running 5 of 5 agents. Stop one, or wait for one to finish, to start another.")]
    [Arguments(true, "At max capacity (5 agents)", "The machine is at capacity. Stop one, or wait for one to finish, to start another.")]
    public Task A_full_daemon_is_named_and_the_next_send_still_resumes(bool launchAccepted, string reason, string worded) => Run(async rig => {
        OfferResume(rig);
        if (!launchAccepted) rig.Launch.Next = new(false, null, reason);
        var vm = await rig.ReadyAsync();
        vm.Text = "carry on";

        await vm.SendCommand.Execute().ToTask();
        if (launchAccepted) rig.Failures.OnNext(new LaunchFailure(LaunchedId, reason));
        await vm.PendingEvaluationForTesting;

        await Assert.That(vm.Error).IsEqualTo(worded);
        await Assert.That((vm.Text, vm.ResumesSession, vm.IsResuming)).IsEqualTo(("carry on", true, false));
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

    /// <summary>A resume carries no files, so Send takes them to a new session.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Send_with_files_staged_hands_off_a_resumable_session() => Run(async rig => {
        OfferResume(rig);
        var vm = await rig.ReadyAsync();
        vm.Tray.AddAll([Chip("a.png")]);
        await Assert.That((vm.ResumesSession, vm.ShowsChoices)).IsEqualTo((false, true));

        await vm.SendCommand.Execute().ToTask();

        var request = rig.Launch.Requests.Single();
        await Assert.That(request.Resume).IsNull();
        await Assert.That(request.Handoff!.SourceSessionId).IsEqualTo(SessionId);
        await Assert.That(request.AttachmentIds).IsNotNull();
    });
}
