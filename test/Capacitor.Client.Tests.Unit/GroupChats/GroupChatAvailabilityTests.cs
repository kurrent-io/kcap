using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Capacitor.Client.Tests.Unit.GroupChats;

/// Whether the server offers group chat, read once per lane connection.
public class GroupChatAvailabilityTests {
    /// A read with no answer (a timeout, a failed call) is retried with backoff rather than read as "not offered";
    /// the dormant lane's false comes first.
    [Test]
    public async Task A_read_with_no_answer_is_retried_until_the_server_answers() {
        var lane = new FakeServerLane();
        var time = new FakeTimeProvider();
        var launch = Substitute.For<ILaunchClient>();
        var answers = new Queue<IReadOnlySet<string>?>([null, null, new HashSet<string> { GroupChatLaunchFeatures.GroupChat }]);
        launch.GetLaunchFeaturesAsync(default).ReturnsForAnyArgs(_ => Task.FromResult(answers.Dequeue()));
        var seen = new List<bool>();
        using var _ = new GroupChatAvailability(launch, lane, time).Available.Subscribe(seen.Add);

        lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Epoch: 1));
        for (var i = 0; i < 2; i++) {
            await Until(() => launch.ReceivedCalls().Count() == i + 1);
            time.Advance(GroupChatAvailability.MaxRetryWait);
        }
        await Until(() => seen.Contains(true));

        await Assert.That(seen).IsEquivalentTo([false, true]);
        await Assert.That(launch.ReceivedCalls().Count()).IsEqualTo(3);
    }

    /// An answer without the feature is final for the connection.
    [Test]
    public async Task A_server_that_answers_without_the_feature_is_not_asked_again() {
        var lane = new FakeServerLane();
        var time = new FakeTimeProvider();
        var launch = Substitute.For<ILaunchClient>();
        launch.GetLaunchFeaturesAsync(default).ReturnsForAnyArgs(Task.FromResult<IReadOnlySet<string>?>(new HashSet<string>()));
        var seen = new List<bool>();
        using var _ = new GroupChatAvailability(launch, lane, time).Available.Subscribe(seen.Add);

        lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Epoch: 1));
        await Until(() => launch.ReceivedCalls().Any());
        time.Advance(GroupChatAvailability.MaxRetryWait);
        await Task.Delay(50);

        await Assert.That(seen).IsEquivalentTo([false]);
        await Assert.That(launch.ReceivedCalls().Count()).IsEqualTo(1);
    }

    static async Task Until(Func<bool> condition) {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        if (!condition()) throw new TimeoutException("condition never held");
    }
}
