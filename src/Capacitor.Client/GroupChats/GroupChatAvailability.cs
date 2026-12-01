using System.Reactive.Linq;
using Capacitor.Remote.Models;

namespace Capacitor.Client.GroupChats;

/// The server's launch-feature list, read once per lane connection. The feature is listed only while the
/// server offers group chat, so an older server, one without the method and a failed read all read as false.
public sealed class GroupChatAvailability(ILaunchClient launch, IServerLane lane) {
    public const string LaunchFeature = GroupChatLaunchFeatures.GroupChat;

    /// False while signed out or dormant; a reconnecting lane keeps its last answer until it connects again.
    public IObservable<bool> Available { get; } = lane.Status
        .DistinctUntilChanged(s => (s.State, s.Epoch))
        .Select(s => s.State switch {
            ServerLaneState.Connected => Observable.FromAsync(launch.GetLaunchFeaturesAsync)
                .Select(features => features?.Contains(LaunchFeature) == true),
            ServerLaneState.SignedOut or ServerLaneState.Dormant => Observable.Return(false),
            _ => Observable.Empty<bool>(),
        })
        .Switch()
        .DistinctUntilChanged()
        .Replay(1)
        .RefCount();
}
