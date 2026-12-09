namespace Capacitor.App.Services.Update;

/// The user's beta-updates choice, kept in app state. Null means no choice has been made.
public sealed class BetaUpdatesSetting {
    readonly IAppStateStore _store;
    readonly Lock _lock = new();
    bool? _choice;

    BetaUpdatesSetting(IAppStateStore store, bool? choice) {
        _store = store;
        _choice = choice;
    }

    public static async Task<BetaUpdatesSetting> LoadAsync(IAppStateStore store) => From(store, await store.LoadAsync().ConfigureAwait(false));

    /// Over a state the caller has already read from <paramref name="store"/>.
    public static BetaUpdatesSetting From(IAppStateStore store, AppState state) => new(store, state.BetaUpdates);

    public bool? Choice {
        get {
            lock (_lock) return _choice;
        }
    }

    /// <summary>
    /// Records what the install derives for itself while no choice is recorded, so it outlives the version
    /// the derivation read. An install that follows stable records nothing: a stored <c>false</c> would then
    /// read as a choice the user made, and a later beta install would never offer prereleases again.
    /// </summary>
    public Task RecordDerivedAsync(bool followsBeta) =>
        followsBeta && Choice is null ? SetAsync(true) : Task.CompletedTask;

    /// A failed write keeps the choice for this run. Each write stores the choice current when it
    /// runs, so overlapping changes cannot leave an older one on disk.
    public Task SetAsync(bool enabled) {
        lock (_lock) _choice = enabled;
        return _store.UpdateAsync(state => state with { BetaUpdates = Choice });
    }
}
