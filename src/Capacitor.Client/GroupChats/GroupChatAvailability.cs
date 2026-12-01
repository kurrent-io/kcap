using System.Reactive.Linq;
using Capacitor.Remote.Models;

namespace Capacitor.Client.GroupChats;

/// The server's launch-feature list, read once per lane connection. The feature is listed only while the server offers
/// group chat, so an older server and one without the method read as false. A read with no answer is retried with
/// backoff and says nothing until one comes, so a timeout never reads as "not offered".
public sealed class GroupChatAvailability(ILaunchClient launch, IServerLane lane, TimeProvider? time = null) {
    public const string LaunchFeature = GroupChatLaunchFeatures.GroupChat;
    public static readonly TimeSpan FirstRetryWait = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(30);

    readonly TimeProvider _time = time ?? TimeProvider.System;

    /// False while signed out or dormant; a reconnecting lane keeps its last answer until it connects again.
    public IObservable<bool> Available => field ??= lane.Status
        .DistinctUntilChanged(s => (s.State, s.Epoch))
        .Select(s => s.State switch {
            ServerLaneState.Connected => Observable.FromAsync(ReadAsync),
            ServerLaneState.SignedOut or ServerLaneState.Dormant => Observable.Return(false),
            _ => Observable.Empty<bool>(),
        })
        .Switch()
        .DistinctUntilChanged()
        .Replay(1)
        .RefCount();

    async Task<bool> ReadAsync(CancellationToken ct) {
        var wait = FirstRetryWait;
        while (true) {
            if (await launch.GetLaunchFeaturesAsync(ct).ConfigureAwait(false) is { } features) return features.Contains(LaunchFeature);
            await Task.Delay(wait, _time, ct).ConfigureAwait(false);
            wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, MaxRetryWait.Ticks));
        }
    }
}
