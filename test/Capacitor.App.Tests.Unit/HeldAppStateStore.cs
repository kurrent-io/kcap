using Capacitor.App.Services;

namespace Capacitor.App.Tests.Unit;

/// Holds the first claimed LoadAsync until Release. The held result preserves inline
/// continuations for the late-adoption assertion; FirstLoadStarted acknowledges ownership.
sealed class HeldAppStateStore(AppState state) : IAppStateStore {
    readonly TaskCompletionSource<AppState> _first = new();
    readonly TaskCompletionSource<bool> _firstLoadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int _loads;

    public Task FirstLoadStarted => _firstLoadStarted.Task;

    public Task<AppState> LoadAsync() {
        if (Interlocked.Increment(ref _loads) != 1) return Task.FromResult(state);
        _firstLoadStarted.SetResult(true);
        return _first.Task;
    }

    public Task<bool> UpdateAsync(Func<AppState, AppState> mutate) => Task.FromResult(true);

    public void Release() => _first.SetResult(state);
}
