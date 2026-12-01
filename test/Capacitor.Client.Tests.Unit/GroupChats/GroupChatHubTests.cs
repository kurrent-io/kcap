using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using Microsoft.AspNetCore.SignalR;
using NSubstitute;
using TUnit.Assertions.Enums;

namespace Capacitor.Client.Tests.Unit.GroupChats;

public class GroupChatHubTests {
    [Test]
    public async Task Availability_needs_the_launch_feature() {
        var launch = Substitute.For<ILaunchClient>();
        launch.GetLaunchFeaturesAsync(default).ReturnsForAnyArgs(new HashSet<string> { "base-ref/1" });
        var lane = new FakeServerLane();
        var seen = new List<bool>();
        using var _ = new GroupChatAvailability(launch, lane).Available.Subscribe(seen.Add);

        lane.StatusSubject.OnNext(new(ServerLaneState.Connected));

        await Assert.That(seen).IsEquivalentTo([false]);
    }

    [Test]
    public async Task A_null_feature_list_is_unavailable() {
        var launch = Substitute.For<ILaunchClient>();
        launch.GetLaunchFeaturesAsync(default).ReturnsForAnyArgs((IReadOnlySet<string>?)null);
        var lane = new FakeServerLane();
        var seen = new List<bool>();
        using var _ = new GroupChatAvailability(launch, lane).Available.Subscribe(seen.Add);

        lane.StatusSubject.OnNext(new(ServerLaneState.Connected));

        await Assert.That(seen).IsEquivalentTo([false]);
    }

    [Test]
    public async Task The_listed_feature_is_available_until_signed_out() {
        var launch = Substitute.For<ILaunchClient>();
        launch.GetLaunchFeaturesAsync(default).ReturnsForAnyArgs(new HashSet<string> { GroupChatLaunchFeatures.GroupChat });
        var lane = new FakeServerLane();
        var availability = new GroupChatAvailability(launch, lane);
        var seen = new List<bool>();
        using var _ = availability.Available.Subscribe(v => { lock (seen) seen.Add(v); });

        lane.StatusSubject.OnNext(new(ServerLaneState.Connected));
        await availability.Available.FirstAsync(v => v).ToTask().WaitAsync(TimeSpan.FromSeconds(10));
        lane.StatusSubject.OnNext(new(ServerLaneState.SignedOut));

        bool[] snapshot;
        lock (seen) snapshot = [.. seen];
        await Assert.That(snapshot).IsEquivalentTo([false, true, false], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Features_are_read_once_per_connection() {
        var launch = Substitute.For<ILaunchClient>();
        launch.GetLaunchFeaturesAsync(default).ReturnsForAnyArgs(new HashSet<string>());
        var lane = new FakeServerLane();
        using var _ = new GroupChatAvailability(launch, lane).Available.Subscribe(_ => { });

        lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Epoch: 1));
        lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Epoch: 1));
        lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Epoch: 2));

        await launch.ReceivedWithAnyArgs(2).GetLaunchFeaturesAsync(default);
    }

    [Test]
    [Arguments("Failed to invoke 'SubscribeToGroupChat' due to an error on the server. HubException: Method does not exist.", HubCallResult.Failed, "missing")]
    [Arguments("An unexpected error occurred invoking 'SubscribeToGroupChat' on the server. HubException: Group chat not found.", HubCallResult.Denied, null)]
    [Arguments("An unexpected error occurred invoking 'SubscribeToGroupChat' on the server. HubException: boom", HubCallResult.Failed, null)]
    public async Task A_group_hub_refusal_is_classified(string message, HubCallResult result, string? reason) {
        var outcome = ServerConnectionService.GroupChatRefusal(new HubException(message), HubMethods.SubscribeToGroupChat);

        await Assert.That(outcome.Result).IsEqualTo(result);
        if (reason is not null) await Assert.That(outcome.Reason).IsEqualTo(reason);
    }
}
