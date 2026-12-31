using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

static class TestStorage {
    public static StorageWatch Watch(DaemonStatusNotifier notifier, Func<StorageProblem?>? check = null, TimeProvider? time = null) =>
        new(check ?? (() => null), notifier, time ?? TimeProvider.System, NullLogger<StorageWatch>.Instance);
}
