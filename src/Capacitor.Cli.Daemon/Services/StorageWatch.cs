using Capacitor.Cli.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>Checks every <see cref="Interval"/> that the folders kcap keeps its data in take a write, and tells status
/// subscribers when that changes.</summary>
internal sealed partial class StorageWatch(
        Func<StorageProblem?, StorageProblem?> check, DaemonStatusNotifier notifier, TimeProvider time, ILogger<StorageWatch> logger) : BackgroundService {
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    volatile StorageProblem? _problem;

    public StorageProblem? Problem => _problem;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        // A write to a stalled disk must not hold up the daemon's start.
        await Task.Yield();

        using var timer = new PeriodicTimer(Interval, time);

        try {
            do CheckNow();
            while (await timer.WaitForNextTickAsync(stoppingToken));
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal void CheckNow() {
        var found = check(_problem);
        if (found == _problem) return;

        _problem = found;
        if (found is null) LogWritable();
        else LogRefused(found.Folder, found.Kind);
        notifier.Pulse();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "kcap can't write to {Folder}: {Kind}")]
    partial void LogRefused(string folder, string kind);

    [LoggerMessage(Level = LogLevel.Information, Message = "kcap can write its data again")]
    partial void LogWritable();
}
