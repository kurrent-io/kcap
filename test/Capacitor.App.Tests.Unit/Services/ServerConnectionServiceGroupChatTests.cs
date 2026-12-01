using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Capacitor.Remote.Models;

namespace Capacitor.App.Tests.Unit.Services;

[NotInParallel(nameof(HubTestHost))]
public class ServerConnectionServiceGroupChatTests {
    static async Task<ServerConnectionService> ConnectedAsync(HubTestHost host) {
        var lane = new ServerConnectionService(TimeProvider.System, host.Url, () => Task.FromResult<string?>(null));
        lane.Start();
        await lane.Status.Where(s => s.State == ServerLaneState.Connected).Take(1).ToTask().WaitAsync(TimeSpan.FromSeconds(30));
        return lane;
    }

    [Test]
    public async Task A_push_reaches_GroupChatChanged() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = await ConnectedAsync(host);
        var changed = lane.GroupChatChanged.Take(1).ToTask();

        await host.BroadcastAsync(HubBroadcasts.GroupChatChanged, new GroupChatChangedArgsDto { GroupId = "g1" });

        await Assert.That(await changed.WaitAsync(TimeSpan.FromSeconds(10))).IsEqualTo("g1");
    }

    /// The test hub has no group chat methods, which is how an older server answers.
    [Test]
    public async Task An_older_server_without_the_method_reads_as_failed() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = await ConnectedAsync(host);

        var (outcome, detail) = await lane.SubscribeToGroupChatAsync("g1", CancellationToken.None);
        var unsubscribed = await lane.UnsubscribeFromGroupChatAsync("g1", CancellationToken.None);

        await Assert.That(outcome).IsEqualTo(HubCallOutcome.Failed("missing"));
        await Assert.That(detail).IsNull();
        await Assert.That(unsubscribed).IsEqualTo(HubCallOutcome.Failed("missing"));
    }

    [Test]
    public async Task A_lane_without_a_connection_answers_not_connected() {
        await using var lane = new ServerConnectionService(TimeProvider.System, "http://127.0.0.1:1", () => Task.FromResult<string?>(null));

        var (outcome, detail) = await lane.SubscribeToGroupChatAsync("g1", CancellationToken.None);

        await Assert.That(outcome).IsEqualTo(HubCallOutcome.NotConnected);
        await Assert.That(detail).IsNull();
    }
}
