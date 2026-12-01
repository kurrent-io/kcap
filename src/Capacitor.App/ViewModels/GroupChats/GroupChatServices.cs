using Capacitor.App.Services;
using Capacitor.Client.GroupChats;

namespace Capacitor.App.ViewModels.GroupChats;

/// What a workspace needs to follow a group; one per app. Null in tests and from builds that predate the feature.
public sealed record GroupChatServices(
        IGroupChatClient Client, IServerLane Lane, GroupChatAvailability Availability, IAgentDirectory Directory,
        SessionAccessService Access, SessionEventsReader ReadEvents, IRemoteAgentsService RemoteAgents,
        IObservable<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>> ModelCatalog) {
    /// A linked session's windowed feed under its own access lease.
    public IPagedTranscriptFeed OpenSession(string sessionId, string vendor, TimeProvider time, Action<string> log) =>
        GroupTranscriptFeed.OpenSession(sessionId, vendor, Access, ReadEvents, Lane, time, log);
}
