using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.Remote.Models;

namespace Capacitor.Client.GroupChats;

/// The group details the app's open views hold, latest per holder; one per app.
public sealed class HeldGroupChats : IDisposable {
    readonly Lock _lock = new();
    readonly Dictionary<object, GroupChatDetailDto> _byHolder = new(ReferenceEqualityComparer.Instance);
    readonly BehaviorSubject<IReadOnlyList<GroupChatDetailDto>> _details = new([]);

    /// Replays the current set on subscribe.
    public IObservable<IReadOnlyList<GroupChatDetailDto>> Details => _details.AsObservable();

    /// Null releases what the holder held.
    public void Hold(object holder, GroupChatDetailDto? detail) {
        lock (_lock) {
            if (detail is null ? !_byHolder.Remove(holder) : _byHolder.TryGetValue(holder, out var held) && held == detail) return;
            if (detail is not null) _byHolder[holder] = detail;
            _details.OnNext([.. _byHolder.Values]);
        }
    }

    public void Dispose() => _details.Dispose();
}
