using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Tests.Unit.ViewModels;

public class QuitAndStopDaemonViewModelTests {
    static readonly QuitStopResult Stopped = new(true, AgentsNotResuming.None);

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(true, "won't resume")]
    [Arguments(false, "may not resume")]
    public Task Agents_that_will_not_resume_are_named_before_the_app_quits(bool certain, string title) => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var (stops, quits) = (0, 0);
        using var vm = new QuitAndStopDaemonViewModel(
            new BehaviorSubject<DaemonActivity?>(new DaemonActivity(2, true)), () => true,
            () => { stops++; return Task.FromResult(new QuitStopResult(true, new AgentsNotResuming(["Fix the login bug"], certain))); }, () => quits++);

        await vm.StopCommand.Execute().ToTask();
        await Assert.That(quits).IsEqualTo(0);
        await Assert.That(vm.Title).Contains(title);
        await Assert.That(vm.Message).Contains("Fix the login bug");
        await Assert.That(vm.CanCancel).IsFalse();

        await vm.StopCommand.Execute().ToTask();
        await Assert.That((stops, quits)).IsEqualTo((1, 1));
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Every_agent_that_will_not_resume_is_named() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        string[] names = [.. Enumerable.Range(1, 12).Select(n => $"agent {n:00}")];
        using var vm = new QuitAndStopDaemonViewModel(
            new BehaviorSubject<DaemonActivity?>(null), () => true,
            () => Task.FromResult(new QuitStopResult(true, new AgentsNotResuming(names, true))), () => { });

        await vm.StopCommand.Execute().ToTask();

        await Assert.That(names.Where(name => !vm.Message.Contains(name))).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_unknown_loss_is_said_before_the_app_quits() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var quits = 0;
        using var vm = new QuitAndStopDaemonViewModel(
            new BehaviorSubject<DaemonActivity?>(null), () => true,
            () => Task.FromResult(new QuitStopResult(true, new AgentsNotResuming([], false))), () => quits++);

        await vm.StopCommand.Execute().ToTask();

        await Assert.That(quits).IsEqualTo(0);
        await Assert.That(vm.Title).Contains("may not resume");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_app_quits_only_after_the_daemon_is_confirmed_stopped() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var stop = new TaskCompletionSource<QuitStopResult>();
        var quits = 0;
        using var vm = new QuitAndStopDaemonViewModel(
            new BehaviorSubject<DaemonActivity?>(new DaemonActivity(2, true)), () => true, () => stop.Task, () => quits++);

        var run = vm.StopCommand.Execute().ToTask();
        await Assert.That(vm.IsStopping).IsTrue();
        await Assert.That(quits).IsEqualTo(0);

        stop.SetResult(Stopped);
        await run;
        await Assert.That(quits).IsEqualTo(1);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_failed_stop_keeps_the_app_open_and_can_be_retried() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var results = new Queue<QuitStopResult>([QuitStopResult.Failed, Stopped]);
        var quits = 0;
        using var vm = new QuitAndStopDaemonViewModel(
            new BehaviorSubject<DaemonActivity?>(null), () => false, () => Task.FromResult(results.Dequeue()), () => quits++);

        await vm.StopCommand.Execute().ToTask();
        await Assert.That(quits).IsEqualTo(0);
        await Assert.That(vm.IsStopping).IsFalse();
        await Assert.That(vm.Message).IsEqualTo(QuitAndStopDaemonViewModel.FailedMessage);

        await vm.StopCommand.Execute().ToTask();
        await Assert.That(quits).IsEqualTo(1);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Cancel_closes_without_stopping_anything() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var stops = 0;
        var closes = 0;
        using var vm = new QuitAndStopDaemonViewModel(
            new BehaviorSubject<DaemonActivity?>(null), () => false, () => { stops++; return Task.FromResult(Stopped); }, () => { });
        using var closed = vm.CloseRequested.Subscribe(_ => closes++);

        await vm.CancelCommand.Execute().ToTask();

        await Assert.That((stops, closes)).IsEqualTo((0, 1));
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_question_follows_the_agents_running_while_it_is_open() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var activity = new BehaviorSubject<DaemonActivity?>(new DaemonActivity(0, false));
        using var vm = new QuitAndStopDaemonViewModel(activity, () => true, () => Task.FromResult(Stopped), () => { });
        await Assert.That(vm.Message).StartsWith("No agents are running.");

        activity.OnNext(new DaemonActivity(1, true));
        await Assert.That(vm.Message).StartsWith("1 running agent is stopped");
    });

    [Test]
    public async Task Agents_the_daemon_cannot_resume_are_said_to_be_lost() {
        await Assert.That(QuitAndStopDaemonViewModel.Question(2, resumes: true)).Contains("resume");
        await Assert.That(QuitAndStopDaemonViewModel.Question(2, resumes: false)).Contains("uncommitted work");
    }
}
