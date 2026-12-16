using Capacitor.App.Platform.Linux;
using Capacitor.App.Platform.Windows;
using System.Text;
using Capacitor.App.Services;

namespace Capacitor.App.Platform;

public abstract class SingleInstanceLock : IDisposable {
    /// macOS enforces one copy of a bundle itself.
    public static SingleInstanceLock Unenforced { get; } = new UnenforcedSingleInstanceLock();

    /// Null when another copy holds the lock. That copy has been asked to show its window, to open
    /// <paramref name="link"/> when this launch carries one, or to open its uninstall when <paramref name="uninstall"/>
    /// says this launch came from Windows to remove the app.
    public static SingleInstanceLock? Acquire(TimeSpan waitForRelease, bool uninstall = false, string? link = null) {
        if (OperatingSystem.IsWindows()) return WindowsSingleInstanceLock.AcquireForThisExecutable(waitForRelease, uninstall, link);
        if (OperatingSystem.IsLinux()) return LinuxSingleInstanceLock.AcquireForThisUser(waitForRelease, link);
        return Unenforced;
    }

    /// Raised on a background thread.
    public abstract event Action? ShowRequested;

    /// A kcap:// link a later launch was started with, raised on a background thread. Links that arrive before
    /// anyone listens are held for the first listener. macOS hands links to the running copy itself.
    public virtual event Action<string>? LinkRequested { add { } remove { } }

    /// Raised on a background thread, only on Windows.
    public virtual event Action? UninstallRequested { add { } remove { } }

    /// The most a running copy reads of a link. A longer one opens on the web from the launch that carried it.
    protected const int MaxLinkBytes = 8192;

    protected static byte[]? LinkBytes(string link) =>
        Encoding.UTF8.GetByteCount(link) <= MaxLinkBytes ? Encoding.UTF8.GetBytes(link) : null;

    /// Whatever the launch wrote before closing its end, within <paramref name="limit"/> in all. Each read is started
    /// before the deadline cancels it, so one whose bytes are already here completes however late the thread pool ran
    /// the previous continuation.
    protected static async Task<string?> ReadLinkAsync(Func<Memory<byte>, CancellationToken, ValueTask<int>> read, TimeSpan limit) {
        var buffer = new byte[MaxLinkBytes + 1];
        var length = 0;
        var started = TimeProvider.System.GetTimestamp();
        while (length < buffer.Length) {
            using var cancel = new CancellationTokenSource();
            var pending = read(buffer.AsMemory(length), cancel.Token);
            var remaining = limit - TimeProvider.System.GetElapsedTime(started);
            using var deadline = new CancellationTokenSource(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, TimeProvider.System);
            using var armed = deadline.Token.Register(cancel.Cancel);
            var count = await pending;
            if (count == 0) break;
            length += count;
        }
        return length is 0 or > MaxLinkBytes ? null : Encoding.UTF8.GetString(buffer, 0, length);
    }

    /// For a link a running copy did not confirm it took: the web page still opens, as it would without the app.
    public static void OpenOnTheWeb(string link) {
        if (AppLink.Parse(link) is { } parsed) new ShellUrlOpener().Open(parsed.WebFallback());
    }

    public virtual void Dispose() => GC.SuppressFinalize(this);
}
