using Velopack;
using Velopack.Sources;

namespace Capacitor.App.Services.Update;

/// IAppUpdater over Velopack's UpdateManager. Prereleases are offered when the user opted in, or, with no
/// choice made, when the install came from another channel or the running version is itself a prerelease.
public sealed class VelopackAppUpdater : IAppUpdater {
    readonly ChannelReadableUpdateManager _manager;
    readonly Func<bool?> _betaChoice;
    UpdateInfo? _lastCheck;

    public VelopackAppUpdater(string feed, Func<bool?> betaChoice) {
        _betaChoice = betaChoice;
        var source = new PrereleaseFilteringSource(new SimpleWebSource(feed), () => AllowsPrerelease);
        _manager = new ChannelReadableUpdateManager(source);
    }

    /// UpdateManager keeps the channel it searches, and the install's, for its subclasses only.
    sealed class ChannelReadableUpdateManager(IUpdateSource source) : UpdateManager(source) {
        internal bool HasNonDefaultChannel => IsNonDefaultChannel;
    }

    public bool IsAvailable => _manager.IsInstalled;
    public string? InstalledVersion => _manager.CurrentVersion?.ToString();
    public bool AllowsPrerelease => _betaChoice() ?? InstallFollowsBeta;

    /// <summary>
    /// What this install follows while no choice is recorded: the channel it was installed from, then the
    /// version it is running. An update replaces the running version with a stable one, so only the channel
    /// survives it — <see cref="BetaUpdatesSetting.RecordDerivedAsync"/> writes this answer down once so a
    /// beta user is never moved to stable by the update itself.
    /// </summary>
    internal bool InstallFollowsBeta => FollowsBeta(_manager.HasNonDefaultChannel, _manager.CurrentVersion?.IsPrerelease == true);

    internal static bool FollowsBeta(bool nonDefaultChannel, bool prerelease) => nonDefaultChannel || prerelease;

    public UpdateCandidate? PendingRestart =>
        _manager.UpdatePendingRestart is { } asset ? new UpdateCandidate(asset.Version.ToString(), asset.Version.IsPrerelease) : null;

    public async Task<UpdateCandidate?> CheckAsync(CancellationToken ct) {
        var info = await _manager.CheckForUpdatesAsync().WaitAsync(ct).ConfigureAwait(false);
        _lastCheck = info;
        if (info is null) return null;
        var target = info.TargetFullRelease.Version;
        return new UpdateCandidate(target.ToString(), target.IsPrerelease);
    }

    public Task DownloadAsync(UpdateCandidate candidate, CancellationToken ct, Action<int>? progress = null) {
        var info = _lastCheck;
        if (info is null || info.TargetFullRelease.Version.ToString() != candidate.Version)
            throw new InvalidOperationException($"No check offered {candidate.Version}. Check before downloading.");
        return _manager.DownloadUpdatesAsync(info, progress, ct);
    }

    public void ApplyOnExit(UpdateCandidate candidate) =>
        _manager.WaitExitThenApplyUpdates(AssetFor(candidate), silent: true, restart: true);

    public void ApplyNow(UpdateCandidate candidate) =>
        _manager.ApplyUpdatesAndRestart(AssetFor(candidate));

    VelopackAsset AssetFor(UpdateCandidate candidate) {
        if (_manager.UpdatePendingRestart is { } pending && pending.Version.ToString() == candidate.Version) return pending;
        if (_lastCheck is { } info && info.TargetFullRelease.Version.ToString() == candidate.Version) return info.TargetFullRelease;
        throw new InvalidOperationException($"No downloaded package for {candidate.Version}.");
    }
}
