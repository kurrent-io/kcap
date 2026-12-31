using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;
using DynamicData;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// The launcher's attachment path: the gate, the captured draft an upload is built from, and the
/// draft retained until the daemon confirms the launch. Every test runs inside
/// AvaloniaSession.WithImmediateRxScheduler and carries [NotInParallel("AvaloniaSession")] — the
/// same process-global scheduler HomeViewModelTests pins.
public class HomeAttachmentsTests {
    const string LaunchedId = "0123456789abcdef0123456789abcdef";
    const string SecondLaunchedId = "fedcba9876543210fedcba9876543210";
    const string CapableVersion = "1.0.3";
    const string StaleVersion = "1.0.2";

    sealed class RecordingLaunchClient : ILaunchClient {
        public Task<IReadOnlySet<string>?> GetLaunchFeaturesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>?>(System.Collections.Frozen.FrozenSet<string>.Empty);
        public LaunchRequest? Last;
        public LaunchOutcome Next = new(true, LaunchedId, null);

        public Task<LaunchOutcome> StartAsync(LaunchRequest request, CancellationToken ct) {
            Last = request;
            return Task.FromResult(Next);
        }
    }

    /// Answers as the server connection does when what it was asked to send changes while it waits.
    sealed class WaitingLaunchClient(Action during) : ILaunchClient {
        public Task<LaunchOutcome> StartAsync(LaunchRequest request, CancellationToken ct) {
            during();
            var wanted = request.StillWanted?.Invoke() ?? true;
            return Task.FromResult(new LaunchOutcome(wanted, wanted ? LaunchedId : null, null, Withdrawn: !wanted));
        }

        public Task<IReadOnlySet<string>?> GetLaunchFeaturesAsync(CancellationToken ct) => Task.FromResult<IReadOnlySet<string>?>(null);
    }

    /// Pushes a LaunchFailure for the accepted id before the invoke returns, so the failure is
    /// buffered before StartAsync ever registers the launch.
    sealed class FailureBeforeReturnLaunchClient : ILaunchClient {
        public Task<IReadOnlySet<string>?> GetLaunchFeaturesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>?>(System.Collections.Frozen.FrozenSet<string>.Empty);
        public required Subject<LaunchFailure> Failures { get; init; }
        public required string Reason { get; init; }

        public Task<LaunchOutcome> StartAsync(LaunchRequest request, CancellationToken ct) {
            Failures.OnNext(new LaunchFailure(LaunchedId, Reason));
            return Task.FromResult(new LaunchOutcome(true, LaunchedId, null));
        }
    }

    /// Adds the directory row for the accepted id before the invoke returns — the launch is
    /// already confirmed by the time StartAsync records it.
    sealed class RowBeforeReturnLaunchClient : ILaunchClient {
        public Task<IReadOnlySet<string>?> GetLaunchFeaturesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>?>(System.Collections.Frozen.FrozenSet<string>.Empty);
        public required FakeAgentDirectory Directory { get; init; }

        public Task<LaunchOutcome> StartAsync(LaunchRequest request, CancellationToken ct) {
            Directory.Rows.AddOrUpdate(Row(LaunchedId, request.RepoPath));
            return Task.FromResult(new LaunchOutcome(true, LaunchedId, null));
        }
    }

    static AgentRow Row(string id, string? repoPath) =>
        AgentRow.FromLocal(
            new AgentStatusDto(id, "agent", "claude", repoPath, "Running",
                FlowRunId: null, FlowRole: null, Requester: null, CreatedAt: DateTime.UtcNow, Model: null,
                RequesterDisplay: null),
            new RepoIdentity($"path:{repoPath}", "a"));

    /// Everything a launcher needs to attach: a connected daemon advertising input/2, a connected
    /// lane, a viewer id and a fake clock the retention window is measured on.
    sealed class Rig : IDisposable {
        public FakeDaemonClientService Daemon { get; } = new();
        public RecordingLaunchClient Launch { get; } = new();
        public ScriptedUploader Uploader { get; } = new();
        public Subject<LaunchFailure> Failures { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public Task ViewerGate { get; set; } = Task.CompletedTask;
        public BehaviorSubject<ServerLaneStatus> Lane { get; } = new(new ServerLaneStatus(ServerLaneState.Connected));
        public BehaviorSubject<IReadOnlyList<DaemonInfo>> Daemons { get; } = new([]);
        public FakeAgentDirectory Directory { get; } = new();
        public BehaviorSubject<DaemonListing>? Listing { get; set; }
        public BehaviorSubject<AccountsSnapshotDto?> LocalAccounts { get; } = new(null);
        public CancellationTokenSource Shutdown { get; } = new();
        public HomeViewModel Vm { get; private set; } = null!;

        public HomeViewModel Start(
                string statePath, IReadOnlyList<string>? capabilities = null, ILaunchClient? launch = null,
                Action? openFolderPrivacySettings = null) {
            Daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(connection: "connected"));
            Daemon.StatusSubject.OnNext(new AttachStatus(
                AttachState.Connected, null, capabilities ?? ["input/1", "input/2"]));
            Vm = new HomeViewModel(
                Daemon, new AppStateStore(statePath), launch ?? Launch, () => Task.FromResult<string[]>([]), Time,
                shutdown: Shutdown.Token,
                daemons: Daemons, viewerId: async _ => { await ViewerGate; return "viewer-1"; }, laneStatus: Lane,
                launchFailures: Failures, directory: Directory, uploader: Uploader,
                listing: Listing, localAccounts: LocalAccounts) { OpenFolderPrivacySettings = openFolderPrivacySettings };
            return Vm;
        }

        public void Dispose() {
            Vm?.Dispose();
            Listing?.Dispose();
            LocalAccounts.Dispose();
            Shutdown.Dispose();
            Directory.Dispose();
            Failures.Dispose();
            Lane.Dispose();
            Daemons.Dispose();
        }
    }

    static DaemonInfo Machine(string name, string? version) => new() {
        Name = name, OwnerUserId = "viewer-1", Connected = true, Version = version,
        RepoPaths = ["/remote/repo"], SupportedVendors = ["claude"],
    };

    static StagedAttachment Chip(string name) => new(name, "image/png", new byte[] { 1, 2, 3 });

    /// Stages one chip and a goal, then runs an accepted launch. `duringUpload` runs while the
    /// upload is still in flight — the window a draft has to be edited out from under.
    static async Task<StagedAttachment> LaunchWithDraftAsync(
            Rig rig, string statePath, Func<HomeViewModel, Task>? duringUpload = null,
            Func<HomeViewModel, Task>? beforeStart = null, Action? openFolderPrivacySettings = null) {
        var vm = rig.Start(statePath, openFolderPrivacySettings: openFolderPrivacySettings);
        await vm.SelectRepositoryAsync("/repo/a");
        if (beforeStart is not null) await beforeStart(vm);
        var chip = Chip("a.png");
        vm.Attachments.Accept(new IntakeResult([chip], []));
        vm.Goal = "g";
        if (duringUpload is null) {
            await vm.StartCommand.Execute();
            return chip;
        }

        var gate = new TaskCompletionSource<UploadOutcome>();
        rig.Uploader.Pending = gate;
        var run = vm.StartCommand.Execute().ToTask();
        await duringUpload(vm);
        gate.SetResult(new UploadOutcome(UploadKind.Uploaded, ["u1"], null));
        await run;
        return chip;
    }

    static readonly AccountsSnapshotDto HomeAndWork = new("h1", 1, [
        new("a1", "claude", "/u/.claude", "/u/.claude", "home", "recording"),
        new("a2", "claude", "/u/.claude-work", "/u/.claude-work", "work", "recording"),
    ], [new("claude", "/u/.claude", "/u/.claude")]);

    const string WorkRefusal = "work is not available on this machine. Use the default account or pick another.";

    static DaemonListing LocalListing(bool accounts) => new([
        new DaemonInfo { Name = "daemon-a", OwnerUserId = "viewer-1", Connected = true, SupportsAccountLaunches = accounts },
    ], 1, false);

    /// LaunchWithDraftAsync with this machine listed under the account flag and work picked.
    static Task<StagedAttachment> LaunchWithAccountAsync(Rig rig, string statePath, Func<HomeViewModel, Task> duringUpload) {
        rig.Listing = new(LocalListing(accounts: true));
        rig.LocalAccounts.OnNext(HomeAndWork);
        return LaunchWithDraftAsync(rig, statePath, duringUpload, beforeStart: async vm => {
            await vm.AccountMemoryLoadedForTesting;
            await vm.PickAccountAsync("a2");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_account_removed_during_the_upload_fails_named_with_no_request_and_the_draft_kept() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();

            await LaunchWithAccountAsync(rig, path, _ => {
                rig.LocalAccounts.OnNext(HomeAndWork with { Revision = 2, Accounts = [HomeAndWork.Accounts[0]] });
                return Task.CompletedTask;
            });

            await Assert.That(rig.Launch.Last).IsNull();
            await Assert.That(rig.Vm.StartError).IsEqualTo(WorkRefusal);
            await Assert.That(rig.Vm.StartErrorOffersDefault).IsTrue();
            await Assert.That(rig.Vm.Tray.Count).IsEqualTo(1);
            await Assert.That(rig.Vm.Goal).IsEqualTo("g");

            // The refusal named Claude's account; it does not follow the switch to Codex.
            await rig.Vm.ChooseHarnessAsync("codex");
            await Assert.That(rig.Vm.StartError).IsNull();
            await Assert.That(rig.Vm.StartErrorOffersDefault).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_snapshot_arriving_during_an_in_flight_upload_changes_nothing_about_the_launch() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();

            // The default moves onto work's directory and the person picks home while the files go up.
            await LaunchWithAccountAsync(rig, path, async vm => {
                rig.LocalAccounts.OnNext(HomeAndWork with { Revision = 2, Defaults = [new("claude", "/u/.claude-work", "/u/.claude-work")] });
                await vm.PickAccountAsync("a1");
            });

            await Assert.That(rig.Launch.Last!.AccountId).IsEqualTo("a2");
            await Assert.That(rig.Launch.Last!.AttachmentIds).IsEquivalentTo(new[] { "u1" });
            await Assert.That(rig.Vm.StartError).IsNull();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_target_that_loses_the_flag_during_the_upload_fails_named_and_sends_nothing() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();

            await LaunchWithAccountAsync(rig, path, _ => {
                rig.Listing!.OnNext(LocalListing(accounts: false));
                return Task.CompletedTask;
            });

            await Assert.That(rig.Launch.Last).IsNull();
            await Assert.That(rig.Vm.StartError).IsEqualTo(WorkRefusal);
            await Assert.That(rig.Vm.StartErrorOffersDefault).IsTrue();
            await Assert.That(rig.Vm.Tray.Count).IsEqualTo(1);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Can_attach_follows_sign_in_input_2_locally_and_the_version_gate_remotely() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path, capabilities: ["input/1"]);
            vm.Goal = "go";

            await Assert.That(vm.CanAttach).IsFalse();
            await Assert.That(vm.AttachHint).IsEqualTo("attachments need the daemon updated");

            // A chip staged against a machine that cannot take it blocks Start rather than
            // launching without the files.
            vm.Attachments.Accept(new IntakeResult([Chip("a.png")], []));
            await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsFalse();

            rig.Daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["input/1", "input/2"]));
            await Assert.That(vm.CanAttach).IsTrue();
            await Assert.That(vm.AttachHint).IsNull();
            await Assert.That(await vm.StartCommand.CanExecute.FirstAsync()).IsTrue();

            rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.SignedOut));
            await Assert.That(vm.CanAttach).IsFalse();
            await Assert.That(vm.AttachHint).IsEqualTo("sign in to attach files");
            rig.Lane.OnNext(new ServerLaneStatus(ServerLaneState.Connected));

            // A remote machine is gated on its own advertised version — the local capability list
            // says nothing about what another daemon accepts.
            rig.Daemons.OnNext([Machine("box", StaleVersion)]);
            await vm.SelectMachineAsync("box", isLocal: false);
            await Assert.That(vm.CanAttach).IsFalse();
            await Assert.That(vm.AttachHint).IsEqualTo("attachments need the daemon updated");

            rig.Daemons.OnNext([Machine("box", CapableVersion)]);
            await Assert.That(vm.CanAttach).IsTrue();
            await Assert.That(vm.AttachHint).IsNull();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Launch_is_built_from_the_captured_draft_and_the_gate_reruns_against_it() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path);
            await vm.SelectRepositoryAsync("/repo/a");
            vm.Attachments.Accept(new IntakeResult([Chip("a.png")], []));
            vm.Goal = "g";

            var gate = new TaskCompletionSource<UploadOutcome>();
            rig.Uploader.Pending = gate;
            var run = vm.StartCommand.Execute().ToTask();
            await Assert.That(vm.Uploading).IsTrue();

            await vm.SelectRepositoryAsync("/repo/other");
            await vm.ChooseHarnessAsync("codex");
            gate.SetResult(new UploadOutcome(UploadKind.Uploaded, ["u1"], null));
            await run;

            await Assert.That(rig.Launch.Last!.RepoPath).IsEqualTo("/repo/a");
            await Assert.That(rig.Launch.Last!.Vendor).IsEqualTo(HomeViewModel.DefaultVendor);
            await Assert.That(rig.Launch.Last!.Prompt).IsEqualTo("g");
            await Assert.That(rig.Launch.Last!.AttachmentIds).IsEquivalentTo(new[] { "u1" });
            await Assert.That(vm.Uploading).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_harness_withdrawn_during_the_upload_is_not_launched() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();

            await LaunchWithDraftAsync(rig, path, _ => {
                rig.Daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(connection: "connected", supportedVendors: []));
                return Task.CompletedTask;
            });

            await Assert.That(rig.Launch.Last).IsNull();
            await Assert.That(rig.Vm.StartError).IsEqualTo(HomeViewModel.NoHarnessesNotice(null));
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Empty_goal_with_files_launches() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path);
            await vm.SelectRepositoryAsync("/repo/a");
            vm.Attachments.Accept(new IntakeResult([Chip("a.png")], []));

            await vm.StartCommand.Execute();

            await Assert.That(rig.Launch.Last!.Prompt).IsEqualTo("");
            await Assert.That(rig.Launch.Last!.AttachmentIds).IsEquivalentTo(new[] { "u1" });
            await Assert.That(vm.Tray.Count).IsEqualTo(0);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Upload_failure_sets_start_error_and_launches_nothing() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path);
            await vm.SelectRepositoryAsync("/repo/a");
            vm.Attachments.Accept(new IntakeResult([Chip("a.png")], []));
            vm.Goal = "g";
            rig.Uploader.Next = UploadOutcome.Rejected("that file type isn't allowed");

            await vm.StartCommand.Execute();

            await Assert.That(vm.StartError).IsEqualTo("The server couldn’t accept the files. Check them and try again.");
            await Assert.That(rig.Launch.Last).IsNull();
            await Assert.That(vm.Tray.Count).IsEqualTo(1);
            await Assert.That(vm.Goal).IsEqualTo("g");

            // A 401 is the sign-in case, never raw transport text.
            rig.Uploader.Next = UploadOutcome.Unauthorized("401");
            await vm.StartCommand.Execute();

            await Assert.That(vm.StartError).IsEqualTo("sign in to attach files");
            await Assert.That(rig.Launch.Last).IsNull();
            await Assert.That(vm.SignInVisible).IsTrue();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Started_clears_only_what_was_sent() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path);
            await vm.SelectRepositoryAsync("/repo/a");
            var sent = Chip("a.png");
            var dropped = Chip("c.png");
            vm.Attachments.Accept(new IntakeResult([sent, dropped], []));
            vm.Goal = "g";

            var gate = new TaskCompletionSource<UploadOutcome>();
            rig.Uploader.Pending = gate;
            var run = vm.StartCommand.Execute().ToTask();
            vm.Goal = "edited while sending";
            vm.Attachments.Accept(new IntakeResult([Chip("b.png")], []));
            vm.Tray.Remove(dropped);
            gate.SetResult(new UploadOutcome(UploadKind.Uploaded, ["u1", "u2"], null));
            await run;

            await Assert.That(vm.Goal).IsEqualTo("edited while sending");
            await Assert.That(vm.Tray.Items.Select(f => f.FileName)).IsEquivalentTo(new[] { "b.png" });
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Unusable_id_retains_no_draft_and_says_so() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path);
            rig.Launch.Next = new LaunchOutcome(true, "   ", null);
            await vm.SelectRepositoryAsync("/repo/a");
            vm.Attachments.Accept(new IntakeResult([Chip("a.png")], []));
            vm.Goal = "g";

            await vm.StartCommand.Execute();

            await Assert.That(vm.StartError)
                .IsEqualTo(HomeViewModel.UnusableIdMessage + " — re-attach the files if it did not start");
            await Assert.That(vm.Goal).IsEqualTo("");
            await Assert.That(vm.Tray.Count).IsEqualTo(0);

            // Nothing was retained, so no later failure can bring the draft back.
            rig.Failures.OnNext(new LaunchFailure(LaunchedId, "boom"));
            await Assert.That(vm.Goal).IsEqualTo("");
            await Assert.That(vm.Tray.Count).IsEqualTo(0);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Delayed_failure_restores_a_draft_this_launch_emptied_with_the_real_reason() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var chip = await LaunchWithDraftAsync(rig, path);
            var vm = rig.Vm;

            await Assert.That(vm.Goal).IsEqualTo("");
            await Assert.That(vm.Tray.Count).IsEqualTo(0);

            rig.Failures.OnNext(new LaunchFailure(LaunchedId, "boom"));

            await Assert.That(vm.StartError).IsEqualTo(HomeViewModel.GenericLaunchFailure.TrimEnd('.') + " — your draft is back");
            await Assert.That(vm.Goal).IsEqualTo("g");
            await Assert.That(vm.Tray.Items.Single().Id).IsEqualTo(chip.Id);
        });
    }

    /// <summary>A failed launch of a picked next-work task gives back what was typed and the task, never the composed
    /// text the agent was sent, so a retry carries the task's target again.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Delayed_failure_restores_the_typed_goal_and_the_picked_task() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            await LaunchWithDraftAsync(rig, path, beforeStart: vm =>
                vm.FillFromNextWorkAsync(new("wi:a", "A-1 Fix it", "A-1 Fix it", null, true, "/repo/a", "Recorded context")));
            var vm = rig.Vm;
            await Assert.That(vm.NextWorkSource).IsNull();

            rig.Failures.OnNext(new LaunchFailure(LaunchedId, "boom"));

            await Assert.That(vm.Goal).IsEqualTo("g");
            await Assert.That(vm.NextWorkSource!.Key).IsEqualTo("wi:a");
        });
    }

    /// <summary>After a sign-in the failed launch still gives back what was typed, but not the task: it may be another
    /// person's.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Delayed_failure_after_a_sign_in_restores_the_typed_goal_without_the_task() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            await LaunchWithDraftAsync(rig, path, beforeStart: vm =>
                vm.FillFromNextWorkAsync(new("wi:a", "A-1 Fix it", "A-1 Fix it", null, true, "/repo/a", "Recorded context")));
            var vm = rig.Vm;

            vm.ForgetNextWork();
            rig.Failures.OnNext(new LaunchFailure(LaunchedId, "boom"));

            await Assert.That(vm.Goal).IsEqualTo("g");
            await Assert.That(vm.NextWorkSource).IsNull();
        });
    }

    /// <summary>The composed prompt holds the task's context, so a sign-in during the upload stops it being sent.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_sign_in_during_the_upload_sends_no_picked_task_and_keeps_what_was_typed() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            await LaunchWithDraftAsync(rig, path,
                duringUpload: vm => { vm.ForgetNextWork(); return Task.CompletedTask; },
                beforeStart: vm => vm.FillFromNextWorkAsync(new("wi:a", "A-1 Fix it", "A-1 Fix it", null, true, "/repo/a", "Recorded context")));

            await Assert.That(rig.Launch.Last).IsNull();
            await Assert.That(rig.Vm.StartError).IsEqualTo(HomeViewModel.TaskPickedBeforeSignIn);
            await Assert.That(rig.Vm.Goal).IsEqualTo("g");
            await Assert.That(rig.Vm.Tray.Count).IsEqualTo(1);
        });
    }

    /// <summary>A launch can wait for a connection, and the sign-in can change during that wait too.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_sign_in_while_the_launch_waits_for_a_connection_withdraws_the_picked_task() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            HomeViewModel vm = null!;
            vm = rig.Start(path, launch: new WaitingLaunchClient(() => vm.ForgetNextWork()));
            await vm.FillFromNextWorkAsync(new("wi:a", "A-1 Fix it", "A-1 Fix it", null, true, "/repo/a", "Recorded context"));
            vm.Goal = "g";

            await vm.StartCommand.Execute();

            await Assert.That(vm.StartError).IsEqualTo(HomeViewModel.TaskPickedBeforeSignIn);
            await Assert.That(vm.Goal).IsEqualTo("g");
            await Assert.That(vm.NextWorkSource).IsNull();
        });
    }

    /// <summary>The user can choose a repository while a pick is still finding out whether it may switch machine.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments("viewer-1")]
    [Arguments("viewer-2")]
    public async Task A_dropped_pick_leaves_a_repository_chosen_while_its_machine_was_checked(string owner) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path);
            rig.Daemons.OnNext([Machine("box", null) with { OwnerUserId = owner }]);
            await vm.SelectRepositoryAsync("/repo/before");
            var viewer = new TaskCompletionSource();
            rig.ViewerGate = viewer.Task;

            var fill = vm.FillFromNextWorkAsync(new("wi:a", "A-1 Fix it", "A-1 Fix it", "box", false, "/box/task", "Recorded context"), stillCurrent: () => false);
            await vm.SelectRepositoryAsync("/repo/chosen");
            viewer.SetResult();
            await fill;

            await Assert.That(vm.SelectedRepoPath).IsEqualTo("/repo/chosen");
            await Assert.That(vm.RemoteMachineSelected).IsFalse();
        });
    }

    /// <summary>Going back asks the server about the machine. A machine the user picks meanwhile stays, with its own
    /// default repository, and a Start pressed meanwhile waits to run where the launcher ends up.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(true, "/remote/repo")]
    [Arguments(false, "/studio/prior")]
    public async Task While_a_forgotten_task_is_undone_a_new_machine_wins_and_a_start_waits(bool picksMachine, string expected) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path);
            rig.Daemons.OnNext([Machine("studio", null), Machine("box", null)]);
            await vm.SelectMachineAsync("studio", isLocal: false);
            await vm.SelectRepositoryAsync("/studio/prior");
            await vm.FillFromNextWorkAsync(new("wi:a", "A-1 Fix it", "A-1 Fix it", "box", false, "/box/a", "Recorded context"));
            vm.Goal = "g";
            var viewer = new TaskCompletionSource();
            rig.ViewerGate = viewer.Task;

            vm.ForgetNextWork();
            if (picksMachine) {
                rig.ViewerGate = Task.CompletedTask;
                await vm.SelectMachineAsync("studio", isLocal: false);
            }
            var start = vm.StartCommand.Execute().ToTask();
            await Assert.That(rig.Launch.Last).IsNull();
            rig.ViewerGate = Task.CompletedTask;
            viewer.SetResult();
            await start;

            await Assert.That(vm.SelectedRepoPath).IsEqualTo(expected);
            await Assert.That(rig.Launch.Last!.DaemonName).IsEqualTo("studio");
            await Assert.That(rig.Launch.Last!.RepoPath).IsEqualTo(expected);
        });
    }

    /// <summary>A pick moves the launcher before it shows its task, so a launch sent in between would carry the typed text
    /// to the task's checkout without the task. One whose account goes meanwhile is not sent at all.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_start_pressed_during_a_pick_waits_for_how_it_ends(bool accountHolds) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path);
            rig.Daemons.OnNext([Machine("studio", null), Machine("box", null)]);
            await vm.SelectMachineAsync("studio", isLocal: false);
            await vm.SelectRepositoryAsync("/studio/prior");
            vm.Goal = "g";
            var viewer = new TaskCompletionSource();
            rig.ViewerGate = viewer.Task;

            var fill = vm.FillFromNextWorkAsync(new("wi:a", "A-1 Fix it", "A-1 Fix it", "box", false, "/box/task", "Recorded context"),
                stillCurrent: () => accountHolds);
            var start = vm.StartCommand.Execute().ToTask();
            if (!accountHolds) vm.ForgetNextWork();
            rig.ViewerGate = Task.CompletedTask;
            viewer.SetResult();
            await fill;
            await start;

            if (accountHolds) {
                await Assert.That((rig.Launch.Last!.DaemonName, rig.Launch.Last!.RepoPath)).IsEqualTo(("box", "/box/task"));
                await Assert.That(rig.Launch.Last!.Prompt!).Contains("Recorded context");
                return;
            }
            await Assert.That(rig.Launch.Last).IsNull();
            await Assert.That(vm.StartError).IsEqualTo(HomeViewModel.TaskPickedBeforeSignIn);
            await Assert.That((vm.SelectedMachine, vm.SelectedRepoPath, vm.Goal)).IsEqualTo(("studio", "/studio/prior", "g"));
        });
    }

    /// <summary>The same choice made while the account still holds is not lost to the task's machine either, whether the
    /// account goes before the pick ends or not.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_repository_chosen_while_a_picks_machine_is_checked_wins_over_the_tasks_own(bool accountHolds) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path);
            rig.Daemons.OnNext([Machine("box", null)]);
            await vm.SelectRepositoryAsync("/repo/before");
            var viewer = new TaskCompletionSource();
            rig.ViewerGate = viewer.Task;
            var asked = 0;

            var fill = vm.FillFromNextWorkAsync(new("wi:a", "A-1 Fix it", "A-1 Fix it", "box", false, "/box/task", "Recorded context"),
                stillCurrent: () => ++asked == 1 || accountHolds);
            await vm.SelectRepositoryAsync("/repo/chosen");
            viewer.SetResult();
            await fill;

            await Assert.That(vm.RemoteMachineSelected).IsFalse();
            await Assert.That(vm.SelectedRepoPath).IsEqualTo("/repo/chosen");
            await Assert.That(vm.NextWorkSource?.Key).IsEqualTo(accountHolds ? "wi:a" : null);
        });
    }

    /// <summary>With the task gone, nothing on the launcher explains its checkout, so the next launch must not run there.
    /// A repository the user chose after the pick is theirs.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(null, "/studio/repo")]
    [Arguments("/studio/chosen", "/studio/chosen")]
    public async Task Forgetting_a_picked_task_takes_the_launcher_off_the_checkout_it_chose(string? chosenSince, string expected) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path);
            rig.Daemons.OnNext([Machine("studio", null), Machine("box", null)]);
            await vm.SelectMachineAsync("studio", isLocal: false);
            await vm.SelectRepositoryAsync("/studio/repo");
            await vm.FillFromNextWorkAsync(new("wi:a", "A-1 Fix it", "A-1 Fix it", "box", false, "/box/a", "Recorded context"));
            await vm.FillFromNextWorkAsync(new("wi:b", "B-2 Other", "B-2 Other", "box", false, "/box/b", "Recorded context"));
            await Assert.That(vm.SelectedRepoPath).IsEqualTo("/box/b");
            if (chosenSince is not null) {
                await vm.SelectMachineAsync("studio", isLocal: false);
                await vm.SelectRepositoryAsync(chosenSince);
            }

            vm.ForgetNextWork();

            // Nobody awaits the way back, which reads the saved choices from disk.
            var started = System.Diagnostics.Stopwatch.StartNew();
            while (vm.SelectedRepoPath != expected && started.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(10);
            await Assert.That(vm.SelectedMachine).IsEqualTo("studio");
            await Assert.That(vm.SelectedRepoPath).IsEqualTo(expected);
        });
    }

    /// <summary>Picking the local machine again while the way back to a remote one is checked keeps it, off the task's
    /// checkout.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Keeping_the_local_machine_while_a_dropped_task_is_undone_wins_over_the_way_back() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path);
            var local = vm.SelectedMachine;
            rig.Daemons.OnNext([Machine("studio", null)]);
            await vm.SelectMachineAsync("studio", isLocal: false);
            await vm.SelectRepositoryAsync("/studio/prior");
            await vm.FillFromNextWorkAsync(new("wi:a", "A-1 Fix it", "A-1 Fix it", local, true, "/repo/task", "Recorded context"));
            await Assert.That((vm.SelectedMachine, vm.SelectedRepoPath)).IsEqualTo((local, "/repo/task"));
            var viewer = new TaskCompletionSource();
            rig.ViewerGate = viewer.Task;

            vm.ForgetNextWork();
            await vm.SelectMachineAsync(local, isLocal: true);
            viewer.SetResult();

            // Nobody awaits the way back.
            var started = System.Diagnostics.Stopwatch.StartNew();
            while (vm.SelectedRepoPath == "/repo/task" && started.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(10);
            await Assert.That(vm.RemoteMachineSelected).IsFalse();
            await Assert.That((vm.SelectedMachine, vm.SelectedRepoPath)).IsEqualTo((local, HomeViewModel.ScratchRepoPath));
        });
    }

    /// <summary>A dropped pick puts the launcher back, but never pairs one machine with another's repository.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(true, "studio", "/studio/repo")]
    [Arguments(false, "box", HomeViewModel.ScratchRepoPath)]
    public async Task A_dropped_pick_returns_to_the_machine_it_left_only_while_that_is_the_viewers(bool stillListed, string machine, string repo) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path);
            rig.Daemons.OnNext([Machine("studio", null), Machine("box", null)]);
            await vm.SelectMachineAsync("studio", isLocal: false);
            await vm.SelectRepositoryAsync("/studio/repo");
            var asked = 0;

            await vm.FillFromNextWorkAsync(new("wi:a", "A-1 Fix it", "A-1 Fix it", "box", false, "/box/task", "Recorded context"), stillCurrent: () => {
                if (++asked == 1) return true;
                if (!stillListed) rig.Daemons.OnNext([Machine("box", null)]);
                return false;
            });

            await Assert.That(vm.SelectedMachine).IsEqualTo(machine);
            await Assert.That(vm.SelectedRepoPath).IsEqualTo(repo);
            await Assert.That(vm.NextWorkSource).IsNull();
        });
    }

    /// <summary>A task picked after the launch went out is the composer's now: a late failure hands the files back as a
    /// re-attach line and leaves the newer pick, so the next Start cannot relaunch the failed task.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Delayed_failure_keeps_a_task_picked_since() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            await LaunchWithDraftAsync(rig, path, beforeStart: vm =>
                vm.FillFromNextWorkAsync(new("wi:a", "A-1 Fix it", "A-1 Fix it", null, true, "/repo/a", "Recorded context")));
            var vm = rig.Vm;
            await vm.FillFromNextWorkAsync(new("wi:b", "B-2 Other", "B-2 Other", null, true, "/repo/a", "Other context"));

            rig.Failures.OnNext(new LaunchFailure(LaunchedId, "boom"));

            await Assert.That(vm.NextWorkSource!.Key).IsEqualTo("wi:b");
            await Assert.That(vm.Goal).IsEqualTo("");
            await Assert.That(vm.StartError).EndsWith("re-attach the files to send them again");
        });
    }

    /// <summary>Closing the app mid-upload disposes the view model and cancels its token while
    /// StartAsync is still awaiting the uploader. The flag it clears on the way out must not reach a
    /// disposed subject, and the cancellation is a close rather than a launch failure — the command's
    /// only subscriber is the Enter key, which has no error handler.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_close_during_the_upload_neither_throws_nor_launches() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = new TempDir();

            using (var rig = new Rig()) {
                var vm = await StagedAsync(rig, tmp.PathTo("disposed.json"));
                var gate = new TaskCompletionSource<UploadOutcome>();
                rig.Uploader.Pending = gate;
                var run = vm.StartCommand.Execute().ToTask();

                vm.Dispose();
                gate.SetResult(new UploadOutcome(UploadKind.Unreachable, [], "offline"));

                await run;
                await Assert.That(vm.Uploading).IsFalse();
                await Assert.That(rig.Launch.Last).IsNull();
            }

            using (var rig = new Rig()) {
                var vm = await StagedAsync(rig, tmp.PathTo("cancelled.json"));
                var gate = new TaskCompletionSource<UploadOutcome>();
                rig.Uploader.Pending = gate;
                var run = vm.StartCommand.Execute().ToTask();

                await rig.Shutdown.CancelAsync();
                gate.SetCanceled(rig.Shutdown.Token);

                await run;
                await Assert.That(vm.Uploading).IsFalse();
                await Assert.That(vm.StartError).IsNull();
                await Assert.That(rig.Launch.Last).IsNull();
            }
        });
    }

    /// <summary>A launcher pointed at a repository with one chip and a goal staged.</summary>
    static async Task<HomeViewModel> StagedAsync(Rig rig, string statePath) {
        var vm = rig.Start(statePath);

        await vm.SelectRepositoryAsync("/repo/a");
        vm.Attachments.Accept(new IntakeResult([Chip("a.png")], []));
        vm.Goal = "g";

        return vm;
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Delayed_failure_does_not_restore_over_user_edits_or_a_changed_target() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = new TempDir();
            const string ReAttach = "Couldn't start the session. Try again — re-attach the files to send them again";

            using (var rig = new Rig()) {
                await LaunchWithDraftAsync(rig, tmp.PathTo("a.json"));
                rig.Vm.Goal = "new";
                rig.Failures.OnNext(new LaunchFailure(LaunchedId, "boom"));

                await Assert.That(rig.Vm.StartError).IsEqualTo(ReAttach);
                await Assert.That(rig.Vm.Goal).IsEqualTo("new");
                await Assert.That(rig.Vm.Tray.Count).IsEqualTo(0);
            }

            // Blanking the goal is an edit like any other: an empty goal is not an untouched one.
            using (var rig = new Rig()) {
                await LaunchWithDraftAsync(rig, tmp.PathTo("b.json"), vm => { vm.Goal = ""; return Task.CompletedTask; });
                rig.Failures.OnNext(new LaunchFailure(LaunchedId, "boom"));

                await Assert.That(rig.Vm.StartError).IsEqualTo(ReAttach);
                await Assert.That(rig.Vm.Goal).IsEqualTo("");
            }

            // Added and removed again: the count is back where it started, the tray generation is not.
            using (var rig = new Rig()) {
                await LaunchWithDraftAsync(rig, tmp.PathTo("c.json"), vm => {
                    var extra = Chip("b.png");
                    vm.Attachments.Accept(new IntakeResult([extra], []));
                    vm.Tray.Remove(extra);
                    return Task.CompletedTask;
                });
                rig.Failures.OnNext(new LaunchFailure(LaunchedId, "boom"));

                await Assert.That(rig.Vm.StartError).IsEqualTo(ReAttach);
                await Assert.That(rig.Vm.Tray.Count).IsEqualTo(0);
            }

            using (var rig = new Rig()) {
                await LaunchWithDraftAsync(rig, tmp.PathTo("d.json"), vm => {
                    vm.Attachments.Accept(new IntakeResult([Chip("b.png")], []));
                    return Task.CompletedTask;
                });
                rig.Failures.OnNext(new LaunchFailure(LaunchedId, "boom"));

                await Assert.That(rig.Vm.StartError).IsEqualTo(ReAttach);
                await Assert.That(rig.Vm.Tray.Items.Select(f => f.FileName)).IsEquivalentTo(new[] { "b.png" });
            }

            using (var rig = new Rig()) {
                await LaunchWithDraftAsync(rig, tmp.PathTo("e.json"), openFolderPrivacySettings: () => { });
                await rig.Vm.SelectRepositoryAsync("/repo/elsewhere");
                rig.Failures.OnNext(new LaunchFailure(LaunchedId, "Access to the path '/repo/a' is denied."));

                await Assert.That(rig.Vm.StartError).StartsWith(HomeViewModel.FolderDeniedLead);
                await Assert.That(rig.Vm.StartError).EndsWith("re-attach the files to send them again");
                await Assert.That(rig.Vm.CanRequestRepositoryAccess).IsFalse();
                await Assert.That(rig.Vm.Goal).IsEqualTo("");
                await Assert.That(rig.Vm.Tray.Count).IsEqualTo(0);
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Second_accepted_attachment_launch_replaces_the_retained_bytes_but_the_first_still_reads_re_attach() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path);
            await vm.SelectRepositoryAsync("/repo/a");

            vm.Attachments.Accept(new IntakeResult([Chip("a.png")], []));
            vm.Goal = "first";
            await vm.StartCommand.Execute();

            vm.Attachments.Accept(new IntakeResult([Chip("b.png")], []));
            vm.Goal = "second";
            rig.Launch.Next = new LaunchOutcome(true, SecondLaunchedId, null);
            await vm.StartCommand.Execute();

            rig.Failures.OnNext(new LaunchFailure(LaunchedId, "boom"));
            await Assert.That(vm.StartError).IsEqualTo("Couldn't start the session. Try again — re-attach the files to send them again");
            await Assert.That(vm.Goal).IsEqualTo("");
            await Assert.That(vm.Tray.Count).IsEqualTo(0);

            // The second launch's own bytes are untouched by the first launch's failure.
            rig.Failures.OnNext(new LaunchFailure(SecondLaunchedId, "nope"));
            await Assert.That(vm.StartError).IsEqualTo(HomeViewModel.GenericLaunchFailure.TrimEnd('.') + " — your draft is back");
            await Assert.That(vm.Goal).IsEqualTo("second");
            await Assert.That(vm.Tray.Items.Single().FileName).IsEqualTo("b.png");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Retention_expires_ten_minutes_after_upload_on_the_clock_and_a_late_failure_is_untracked() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            await LaunchWithDraftAsync(rig, path);
            var vm = rig.Vm;

            rig.Time.Advance(TimeSpan.FromMinutes(11));
            rig.Failures.OnNext(new LaunchFailure(LaunchedId, "boom"));

            await Assert.That(vm.StartError).IsNull();
            await Assert.That(vm.Goal).IsEqualTo("");
            await Assert.That(vm.Tray.Count).IsEqualTo(0);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Row_confirmation_and_buffered_failure_before_registration_settle_the_draft() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = new TempDir();

            // A row that predates registration is success: the retained bytes are released, and a
            // later failure for the same id restores nothing.
            using (var rig = new Rig()) {
                var vm = rig.Start(tmp.PathTo("row.json"), launch: new RowBeforeReturnLaunchClient { Directory = rig.Directory });
                await vm.SelectRepositoryAsync("/repo/a");
                vm.Attachments.Accept(new IntakeResult([Chip("a.png")], []));
                vm.Goal = "g";
                await vm.StartCommand.Execute();

                rig.Failures.OnNext(new LaunchFailure(LaunchedId, "boom"));

                await Assert.That(vm.StartError).IsNull();
                await Assert.That(vm.Goal).IsEqualTo("");
                await Assert.That(vm.Tray.Count).IsEqualTo(0);
            }

            // A failure buffered before registration settles the same launch the delayed one does.
            using (var rig = new Rig()) {
                var vm = rig.Start(tmp.PathTo("buffered.json"), launch: new FailureBeforeReturnLaunchClient {
                    Failures = rig.Failures, Reason = "boom",
                });
                await vm.SelectRepositoryAsync("/repo/a");
                var chip = Chip("a.png");
                vm.Attachments.Accept(new IntakeResult([chip], []));
                vm.Goal = "g";
                await vm.StartCommand.Execute();

                await Assert.That(vm.StartError).IsEqualTo(HomeViewModel.GenericLaunchFailure.TrimEnd('.') + " — your draft is back");
                await Assert.That(vm.Goal).IsEqualTo("g");
                await Assert.That(vm.Tray.Items.Single().Id).IsEqualTo(chip.Id);
            }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Non_attachment_failure_reason_with_files_keeps_the_real_reason() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = new TempDir();

            using (var rig = new Rig()) {
                await LaunchWithDraftAsync(rig, tmp.PathTo("denied.json"));
                rig.Failures.OnNext(new LaunchFailure(LaunchedId, "launch_denied_by_owner: default"));

                await Assert.That(rig.Vm.StartError).Contains("consent policy denied");
                await Assert.That(rig.Vm.StartError).EndsWith(" — your draft is back");
            }

            // Only the delivery-side reason gets attachment wording.
            using (var rig = new Rig()) {
                await LaunchWithDraftAsync(rig, tmp.PathTo("unavailable.json"));
                rig.Failures.OnNext(new LaunchFailure(LaunchedId, "attachment_unavailable: 3 of 3 gone"));

                await Assert.That(rig.Vm.StartError)
                    .IsEqualTo("The attached files couldn’t reach the machine. Check that it’s connected, then try again — your draft is back");
            }
        });
    }

    /// Refusals are one line: named chips with their own reason, and the per-message cap grouped
    /// into a single entry rather than repeated per file.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Refused_files_render_one_notice_with_the_cap_grouped() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path);

            vm.Attachments.Accept(new IntakeResult([], [
                new IntakeRefusal("a.png", "is over 10 MB"),
                new IntakeRefusal("c.png", $"only {InputWire.MaxAttachmentsPerPrompt} files per message"),
                new IntakeRefusal("d.png", $"only {InputWire.MaxAttachmentsPerPrompt} files per message"),
            ]));

            await Assert.That(vm.StartError).IsEqualTo(
                "`a.png` is over 10 MB; only 10 files per message — `c.png`, `d.png` not added");

            // The next goal edit is the user moving on — the notice goes with it.
            vm.Goal = "g";
            await Assert.That(vm.StartError).IsNull();
        });
    }

    /// A handler-level failure names no file, so the reason stands on its own rather than being
    /// backticked behind a placeholder name.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_refusal_that_names_no_file_renders_its_reason_alone() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path);

            vm.Attachments.Accept(new IntakeResult([], [new IntakeRefusal("clipboard", "the clipboard could not be read")]));

            await Assert.That(vm.StartError).IsEqualTo("the clipboard could not be read");
        });
    }

    /// A remote daemon's folder denial reads like a local one. Landing after the picker moved back to
    /// local, it must not offer this machine's Privacy settings, which cannot lift it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_remote_folder_denial_landing_after_a_switch_to_local_offers_no_privacy_settings() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path, openFolderPrivacySettings: () => { });
            var local = vm.SelectedMachine;
            rig.Daemons.OnNext([Machine("box", CapableVersion)]);
            await vm.SelectMachineAsync("box", isLocal: false);
            await vm.SelectRepositoryAsync("/remote/repo");
            vm.Attachments.Accept(new IntakeResult([Chip("a.png")], []));
            vm.Goal = "g";
            await vm.StartCommand.Execute();

            await vm.SelectMachineAsync(local, isLocal: true);
            rig.Failures.OnNext(new LaunchFailure(LaunchedId, "Access to the path '/remote/repo' is denied."));

            await Assert.That(vm.StartError).StartsWith(HomeViewModel.FolderDeniedLead);
            await Assert.That(vm.CanRequestRepositoryAccess).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_local_folder_denial_after_an_attachment_launch_offers_privacy_settings() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            using var rig = new Rig();
            var vm = rig.Start(path, openFolderPrivacySettings: () => { });
            await vm.SelectRepositoryAsync("/repo/a");
            vm.Attachments.Accept(new IntakeResult([Chip("a.png")], []));
            vm.Goal = "g";
            await vm.StartCommand.Execute();

            rig.Failures.OnNext(new LaunchFailure(LaunchedId, "Access to the path '/repo/a' is denied."));

            await Assert.That(vm.CanRequestRepositoryAccess).IsTrue();
        });
    }
}
