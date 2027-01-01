using Capacitor.Remote.Models;
using DynamicData;

namespace Capacitor.Client;

/// The server's view of sessions, read from the listing and kept current by its pushes. Every cache
/// is keyed by session id, every observable replays its latest value, and nothing here marshals to
/// the UI thread.
public interface IServerSessionsService {
    /// Every live session the signed-in user may see, whatever the scope; the ownership evidence
    /// for daemon rows, and the live rows under Team.
    IObservableCache<RepoSessionDto, string> Live { get; }
    /// The signed-in user's live sessions, maintained only under Mine; empty under Team.
    IObservableCache<RepoSessionDto, string> MineLive { get; }
    /// The newest ended sessions of the scope, as many pages as were asked for.
    IObservableCache<RepoSessionDto, string> Ended { get; }
    /// All three sets as one read left them, published once per read; replays the latest.
    IObservable<ServerSessionsSnapshot> Snapshots { get; }
    /// Sessions the server deleted, and every listed session when the account changes: the two
    /// removals that are the server's word rather than a page cut or a scope switch.
    IObservable<string> Dropped { get; }
    IObservable<ServerSessionsPaging> Paging { get; }
    /// Live sessions of the scope the listing's offset cap kept out of Live; zero in practice.
    IObservable<int> LiveNotShown { get; }
    /// The signed-in account's ids with every alias the server folds into it; empty until read.
    IObservable<IReadOnlySet<string>> ViewerIds { get; }
    IObservable<string?> ViewerUserId { get; }
    /// True after a successful read in the lane's current connection; false while the lane is down
    /// or after a failed read, when the caches are retained history.
    IObservable<bool> Current { get; }
    /// True once a read in the lane's current connection has finished, whether or not it succeeded;
    /// false while the lane is down. Until then an empty listing means not yet read, not no sessions.
    IObservable<bool> Answered { get; }
    RailScope Scope { get; set; }
    IObservable<RailScope> ScopeChanges { get; }
    /// The project whose ended sessions are paged, or null for every project. Live sessions are listed
    /// whatever the project. A server that does not know the filter pages every project's.
    string? Project { get; set; }
    /// Picks the project and the scope together, so a change of both costs one read.
    void List(string? project, RailScope scope);
    /// A listing whose read has finished, well or not, or cannot go out because the lane is down. Nothing is replayed.
    IObservable<SessionListing> Settled { get; }
    /// One listing page read on its own: nothing it returns reaches the caches.
    Task<ServerSessionsFetch> ReadPageAsync(ServerSessionsQuery query, CancellationToken ct);
    /// Re-reads the live listing and the whole ended prefix and replaces the caches with the result.
    Task ReconcileAsync();
    /// The session whose row is open in the rail: it stays in the snapshot's Ended set when a read
    /// no longer lists it, as ended if it was last listed live, until another (or none) is kept.
    void Keep(string? sessionId);
    /// The account and connection the caches and the pin answer for; replays the latest.
    IObservable<SessionIdentity> Identity { get; }
    string? PinnedSessionId { get; }
    /// Holds a session in the snapshot whether or not a listing supplies it: a listed session pins
    /// at once, any other only once its summary reads back. Nothing is pinned on a failure.
    Task<PinOutcome> PinAsync(string sessionId, PinPresentation presentation, CancellationToken ct);
    void Unpin();
    /// Sessions the snapshot carries whether or not a listing pages them in, each read on its own once and dropped
    /// when the next call leaves it out; the presentation names its owner.
    void Include(IReadOnlyDictionary<string, PinPresentation> sessions);
    /// What a hand-off of an ended session starts from.
    Task<HandoffContextFetch> ReadHandoffContextAsync(string sessionId, CancellationToken ct);
    Task<SummaryFetch> ReadSummaryAsync(string sessionId, CancellationToken ct);
    /// Shows a rename the server applied at once, in every set that lists the session, and holds it
    /// over reads that still carry a title it replaced.
    void ApplyRename(string sessionId, string title);
}
