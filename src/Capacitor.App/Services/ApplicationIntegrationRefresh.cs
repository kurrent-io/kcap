using Capacitor.Cli.Core;

namespace Capacitor.App.Services;

/// <summary>Persists the handoff so interrupted or failed integration repair retries on the next launch.</summary>
internal sealed class ApplicationIntegrationRefresh(ConfigRoot config, IProcessRunner runner) {
    internal const string FileName = "app-integration-refresh-pending";
    /// The exit `kcap refresh` reports when its only unfinished work is a daemon unit waiting for its daemon to
    /// go idle, as `kcap daemon service repoint` reports a deferral. The marker stays for the next launch.
    const int DeferredExit = 3;
    const string RetryNotice = "Some agent integrations could not be refreshed. kcap will retry the next time it opens.";
    static readonly TimeSpan RefreshTimeout = TimeSpan.FromMinutes(3);
    static readonly TimeSpan LockWait = RefreshTimeout + TimeSpan.FromSeconds(30);

    public void Schedule(string bundleRoot) {
        Directory.CreateDirectory(config.Directory);
        using var guard = config.AcquireLock(FileName);
        var staging = config.Path(FileName + "." + Guid.NewGuid().ToString("N"));
        try {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(staging, options))
            using (var writer = new StreamWriter(stream))
                writer.Write(Path.GetFullPath(bundleRoot));
            File.Move(staging, config.Path(FileName), true);
        } finally { if (File.Exists(staging)) File.Delete(staging); }
    }

    public async Task<ProcessResult> RunAsync(string cli, CancellationToken ct) =>
        (await RunLockedAsync(cli, Path.Combine(cli, "..", "..", ".."), requireMarker: false, ct))!;

    /// <summary>The macOS app bundle at <paramref name="bundleRoot"/>, refreshed by its own CLI.</summary>
    public Task<string?> RunPendingAsync(string? bundleRoot, CancellationToken ct) =>
        RunPendingAsync(bundleRoot, bundleRoot is null ? null : Path.Combine(bundleRoot, "Contents", "MacOS", "kcap"), ct);

    /// <param name="bundleRoot">What <see cref="Schedule"/> named: the macOS app bundle, or the Velopack install's root.</param>
    /// <param name="cli">The kcap that install ships.</param>
    /// <returns>The notice the refresh wants shown, else the failure's own; null when there is nothing to say.</returns>
    public async Task<string?> RunPendingAsync(string? bundleRoot, string? cli, CancellationToken ct) {
        try {
            if (bundleRoot is null || cli is null || !File.Exists(config.Path(FileName))) return null;
            var result = await RunLockedAsync(cli, bundleRoot, requireMarker: true, ct);
            if (result is null) return null;
            // The refresh's app-migration stdout is the notices it wrote for the app to show: today the one
            // naming Codex hooks it left untrusted, which Codex then refuses to run. The steps that rewrote them
            // have done so whatever the run's exit code says, so the notices ride with a failure as well.
            var notices = result.Stdout.Trim();
            if (!result.TimedOut && result.ExitCode == DeferredExit) return notices.Length > 0 ? notices : null;
            if (result.TimedOut || result.ExitCode != 0) {
                Console.Error.WriteLine(result.TimedOut
                    ? "kcap: integration refresh timed out."
                    : $"kcap: integration refresh failed: {result.Stderr.Trim()}");
                return notices.Length > 0 ? $"{notices} {RetryNotice}" : RetryNotice;
            }
            return notices.Length > 0 ? notices : null;
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            Console.Error.WriteLine($"kcap: integration refresh failed: {ex}");
            return RetryNotice;
        }
    }

    // Held for the whole refresh so a bundle-move run and an adoption run never overlap. With requireMarker, a
    // marker that is gone or names another bundle means someone else consumed it: null, nothing run.
    async Task<ProcessResult?> RunLockedAsync(string cli, string bundleRoot, bool requireMarker, CancellationToken ct) {
        Directory.CreateDirectory(config.Directory);
        var bundle = Path.TrimEndingDirectorySeparator(Path.GetFullPath(bundleRoot));
        // Off the calling (UI) thread: a second caller waits out the first refresh, then finds the marker gone.
        using var guard = await Task.Run(() => config.AcquireLock(FileName, LockWait), ct);
        var pending = config.Path(FileName);
        var names = File.Exists(pending)
            && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(File.ReadAllText(pending))), bundle,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        if (requireMarker && !names) return null;
        var result = await runner.RunAsync(cli, ["refresh", "--app-migration"],
            new RunOptions(EnvOverlay: new Dictionary<string, string> { [ConfigRoot.ConfigDirEnvVar] = config.Directory },
                Timeout: RefreshTimeout, CancelMode: CancelMode.KillTree), ct);
        ct.ThrowIfCancellationRequested();
        if (result is { TimedOut: false, ExitCode: 0 } && names) File.Delete(pending);
        return result;
    }
}
