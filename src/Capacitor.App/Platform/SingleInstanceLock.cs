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

    /// For a link a running copy did not confirm it took: the web page still opens, as it would without the app.
    public static void OpenOnTheWeb(string link) {
        if (AppLink.Parse(link) is { } parsed) new ShellUrlOpener().Open(parsed.WebFallback());
    }

    public virtual void Dispose() => GC.SuppressFinalize(this);
}
