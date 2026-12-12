namespace Capacitor.App.Services.Update;

/// The user's beta-updates choice, and what the install recorded for itself while no choice was recorded. Kept in
/// app state: both null means the install follows the version it is running.
public sealed class BetaUpdatesSetting {
    readonly IAppStateStore _store;
    readonly Lock _lock = new();
    bool? _choice;
    bool? _derived;

    BetaUpdatesSetting(IAppStateStore store, bool? choice, bool? derived) {
        _store   = store;
        _choice  = choice;
        _derived = derived;
    }

    public static async Task<BetaUpdatesSetting> LoadAsync(IAppStateStore store) => From(store, await store.LoadAsync().ConfigureAwait(false));

    /// Over a state the caller has already read from <paramref name="store"/>.
    public static BetaUpdatesSetting From(IAppStateStore store, AppState state) => new(store, state.BetaUpdates, state.BetaUpdatesDerived);

    /// The user's own answer, which About's switch records. Null until they use it.
    public bool? Choice {
        get {
            lock (_lock) return _choice;
        }
    }

    /// What this install follows while no choice is recorded: the install's own answer, which outlives the
    /// version an update replaces. <c>false</c> only ever comes from the user.
    public bool? FollowsBeta {
        get {
            lock (_lock) return _choice ?? _derived;
        }
    }

    /// <summary>
    /// Records what a beta install derived for itself, apart from the choice so About's switch never carries a
    /// decision the user did not make. An install that follows stable records nothing, and a choice makes the
    /// derivation obsolete.
    /// </summary>
    public Task<bool> RecordDerivedAsync(bool followsBeta) {
        lock (_lock) {
            if (!followsBeta || _choice is not null || _derived == true) return Task.FromResult(true);
            _derived = true;
        }
        return _store.UpdateAsync(state => state with { BetaUpdatesDerived = true });
    }

    /// A failed write keeps the choice for this run. Each write stores the choice current when it
    /// runs, so overlapping changes cannot leave an older one on disk.
    public Task<bool> SetAsync(bool enabled) {
        lock (_lock) {
            _choice  = enabled;
            _derived = null;
        }
        return _store.UpdateAsync(state => state with { BetaUpdates = Choice, BetaUpdatesDerived = null });
    }
}
