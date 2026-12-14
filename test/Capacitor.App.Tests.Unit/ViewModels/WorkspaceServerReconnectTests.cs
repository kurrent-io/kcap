using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.PullRequests;
using DynamicData;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// A local agent's pull requests and work context read the app's server, so the server coming back re-reads them
/// even though the daemon attach never dropped.
[NotInParallel("AvaloniaSession")]
public class WorkspaceServerReconnectTests {
    [Test]
    public Task The_server_coming_back_rereads_pull_requests_with_the_daemon_still_attached() => RunOnUiAsync(async () => {
        var daemon = new FakeDaemonClientService();
        var time = new FakeTimeProvider();
        var source = new FakePullRequestSource(time);
        using var lane = new BehaviorSubject<ServerLaneStatus>(new(ServerLaneState.Connected));
        var vm = new WorkspaceViewModel("agent", daemon, NewActions(), new FakeTerminalAttachClientFactory().Factory, () => new FakeTerminalSurface(), time,
            new RecordingOpener(), new FakePermissionService(), new FakeWorkContextSource(), new ScriptedLocalControlOps(), new NoAttachmentUploader(),
            pullRequests: source, serverLane: lane);
        try {
            daemon.Agents.AddOrUpdate(Agent("agent", "claude", true, sessionId: "session"));
            vm.PullRequests!.SetForeground(true);
            await WaitUntilAsync(() => vm.PullRequests.CanReveal, what: "PR loaded");
            var lists = source.Lists;

            lane.OnNext(new(ServerLaneState.Retrying, "Connection refused", Failure: ConnectionFailure.Refused));
            lane.OnNext(new(ServerLaneState.Connected));

            await WaitUntilAsync(() => source.Lists > lists, what: "PR list read again on reconnect");
            await Assert.That(vm.PullRequests.CanReveal).IsTrue();
        } finally { await vm.TeardownAsync(); }
    });

    /// The daemon runs on this machine, so its reattach says nothing about the server a failed discovery is waiting for.
    [Test]
    public Task Only_the_server_coming_back_ends_a_failed_discoverys_backoff() => RunOnUiAsync(async () => {
        var daemon = new FakeDaemonClientService();
        var time = new FakeTimeProvider();
        var source = new FakePullRequestSource(time) {
            Capability = PullRequestCapabilityKind.Unavailable, CapabilityRetryAt = time.GetUtcNow().UtcDateTime.AddMinutes(5)
        };
        using var lane = new BehaviorSubject<ServerLaneStatus>(new(ServerLaneState.Retrying));
        var vm = new WorkspaceViewModel("agent", daemon, NewActions(), new FakeTerminalAttachClientFactory().Factory, () => new FakeTerminalSurface(), time,
            new RecordingOpener(), new FakePermissionService(), new FakeWorkContextSource(), new ScriptedLocalControlOps(), new NoAttachmentUploader(),
            pullRequests: source, serverLane: lane);
        try {
            daemon.Agents.AddOrUpdate(Agent("agent", "claude", true, sessionId: "session"));
            vm.PullRequests!.SetForeground(true);
            await WaitUntilAsync(() => source.Discoveries >= 1 && !vm.PullRequests.IsReading, what: "failed discovery");
            source.Capability = PullRequestCapabilityKind.Supported;
            var discoveries = source.Discoveries;

            daemon.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));
            daemon.StatusSubject.OnNext(new(AttachState.Connected, null, []));
            await WaitUntilAsync(() => source.Discoveries > discoveries && !vm.PullRequests.IsReading, what: "read on daemon reattach");
            await Assert.That(vm.PullRequests.CanReveal).IsFalse();

            lane.OnNext(new(ServerLaneState.Connected));

            await WaitUntilAsync(() => vm.PullRequests is { CanReveal: true, IsReading: false }, what: "PRs listed when the server is back");
        } finally { await vm.TeardownAsync(); }
    });
}
