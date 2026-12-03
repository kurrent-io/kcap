using System.Collections.Frozen;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.Commands;

namespace Capacitor.App.Tests.Unit.ViewModels;

public class HomeViewModelLaunchFailureSupportTests {
    const string AgentId = "agent-9";

    const string DashedId = "01234567-89ab-cdef-0123-456789abcdef";
    const string PlainId = "0123456789abcdef0123456789abcdef";

    /// Accepts the launch under `id`, running `during` before the call returns.
    sealed class AcceptingLaunchClient(string id = AgentId, Action? during = null) : ILaunchClient {
        public Task<IReadOnlySet<string>?> GetLaunchFeaturesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>?>(FrozenSet<string>.Empty);
        public Task<LaunchOutcome> StartAsync(LaunchRequest request, CancellationToken ct) {
            during?.Invoke();
            return Task.FromResult(new LaunchOutcome(true, id, null));
        }
    }

    /// Starts a launch and fails it; the details lookup answers with `details`.
    static async Task<(HomeViewModel Vm, List<(FeedbackCategory Category, string? Message)> Opened, List<string> Asked)> FailedLaunchAsync(
            string path, string? details, bool feedbackAvailable = true, string id = AgentId, bool failBeforeReturn = false,
            string reason = "unexpected_failure: engine exited", Func<Task<string?>>? lookup = null,
            Action<HomeViewModel>? configure = null) {
        var daemon = new FakeDaemonClientService();
        daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(connection: "connected"));
        daemon.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
        var failures = new Subject<LaunchFailure>();
        var opened = new List<(FeedbackCategory, string?)>();
        var asked = new List<string>();
        var launch = new AcceptingLaunchClient(id, failBeforeReturn ? () => failures.OnNext(new LaunchFailure(id, reason)) : null);
        var vm = new HomeViewModel(
            daemon, new AppStateStore(path), launch, () => Task.FromResult(Array.Empty<string>()),
            TimeProvider.System, launchFailures: failures,
            openFeedback: feedbackAvailable ? (category, message) => opened.Add((category, message)) : null,
            launchFailureDetails: (asking, _) => { asked.Add(asking); return lookup?.Invoke() ?? Task.FromResult(details); }) {
                OpenFolderPrivacySettings = () => { },
            };
        configure?.Invoke(vm);
        vm.Goal = "go";
        await vm.SelectRepositoryAsync("/repo/a");
        await vm.StartCommand.Execute();
        if (!failBeforeReturn) failures.OnNext(new LaunchFailure(id, reason));
        return (vm, opened, asked);
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Details_available_shows_support_button() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            var (vm, _, asked) = await FailedLaunchAsync(path, "engine log line");
            using var _ = vm;

            await Assert.That(vm.CanSendStartErrorToSupport).IsTrue();
            await Assert.That(asked).IsEquivalentTo([AgentId]);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(null, true)]
    [Arguments("", true)]
    [Arguments("engine log line", false)]
    public async Task No_details_or_no_feedback_hides_it(string? details, bool feedbackAvailable) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            var (vm, _, _) = await FailedLaunchAsync(path, details, feedbackAvailable);
            using var _ = vm;

            await Assert.That(vm.StartError).IsNotNull();
            await Assert.That(vm.CanSendStartErrorToSupport).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_new_start_error_withdraws_the_button() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            var (vm, _, _) = await FailedLaunchAsync(path, "engine log line");
            using var _ = vm;
            await Assert.That(vm.CanSendStartErrorToSupport).IsTrue();

            vm.Goal = "something else";
            await vm.SelectRepositoryAsync("/repo/b");

            await Assert.That(vm.CanSendStartErrorToSupport).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Command_opens_feedback_prefilled() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            var (vm, opened, _) = await FailedLaunchAsync(path, "engine log line");
            using var _ = vm;

            await vm.SendStartErrorToSupportCommand.Execute();

            await Assert.That(opened).IsEquivalentTo([(
                FeedbackCategory.Bug,
                (string?) $"Hosted agent launch failed ({HomeViewModel.DefaultVendor}, agent {AgentId}).\n\nengine log line")]);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Both_arrival_orders_look_up_and_name_the_same_agent_id(bool failBeforeReturn) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            var (vm, opened, asked) = await FailedLaunchAsync(path, "log", id: DashedId, failBeforeReturn: failBeforeReturn);
            using var _ = vm;

            await vm.SendStartErrorToSupportCommand.Execute();

            await Assert.That(asked).IsEquivalentTo([PlainId]);
            await Assert.That(opened[0].Message).Contains($"agent {PlainId}).");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_folder_refusal_can_offer_both_the_privacy_settings_and_support() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            var (vm, _, _) = await FailedLaunchAsync(
                path, "log", reason: "Access to the path '/Users/me/Documents/repo' is denied.");
            using var _ = vm;

            await Assert.That(vm.CanRequestRepositoryAccess).IsTrue();
            await Assert.That(vm.CanSendStartErrorToSupport).IsTrue();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_lookup_that_finishes_after_the_banner_moved_on_offers_nothing() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var tmp = TempDir.WithPathTo("app-state.json", out var path);
            var held = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var (vm, _, _) = await FailedLaunchAsync(path, null, lookup: () => held.Task);
            using var _ = vm;
            await Assert.That(vm.StartError).IsNotNull();

            await vm.SelectRepositoryAsync("/repo/b");
            held.SetResult("details of the first launch");
            await Task.Delay(50);

            await Assert.That(vm.CanSendStartErrorToSupport).IsFalse();
        });
    }
}
