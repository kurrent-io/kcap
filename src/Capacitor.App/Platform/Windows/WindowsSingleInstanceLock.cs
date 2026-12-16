using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Capacitor.App.Platform.Windows;

[SupportedOSPlatform("windows")]
public sealed partial class WindowsSingleInstanceLock : SingleInstanceLock {
    readonly Mutex _mutex;
    readonly EventWaitHandle _showRequest;
    readonly EventWaitHandle _uninstallRequest;
    readonly RegisteredWaitHandle _registration;
    readonly RegisteredWaitHandle _uninstallRegistration;
    readonly string _linkPipe;
    readonly CancellationTokenSource _closing = new();

    readonly HeldRequest _uninstall = new();
    readonly HeldLinks _links = new();

    // A launch connects and writes its link at once, so only a stopped one takes this long.
    static readonly TimeSpan LinkTimeout = TimeSpan.FromSeconds(2);
    static readonly TimeSpan BrokenConnectionPause = TimeSpan.FromMilliseconds(100);

    public override event Action? ShowRequested;

    public override event Action<string>? LinkRequested {
        add => _links.Listen(value);
        remove => _links.Ignore(value);
    }

    /// The lock is held before the app can subscribe, and the launch that asked has exited by then, so a request
    /// that arrives in between is held for the first subscriber.
    public override event Action? UninstallRequested {
        add => _uninstall.Listen(value);
        remove => _uninstall.Ignore(value);
    }

    WindowsSingleInstanceLock(Mutex mutex, EventWaitHandle showRequest, EventWaitHandle uninstallRequest, string linkPipe) {
        _mutex = mutex;
        _linkPipe = linkPipe;
        _showRequest = showRequest;
        _uninstallRequest = uninstallRequest;
        _registration = ThreadPool.RegisterWaitForSingleObject(
            _showRequest, (_, _) => ShowRequested?.Invoke(), null, Timeout.Infinite, executeOnlyOnce: false);
        _uninstallRegistration = ThreadPool.RegisterWaitForSingleObject(
            _uninstallRequest, (_, _) => _uninstall.Raise(), null, Timeout.Infinite, executeOnlyOnce: false);
        _ = Task.Run(ReceiveLinksAsync);
    }

    // The path is hashed because a kernel object name cannot contain a backslash.
    public static string NameFor(string executablePath) {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(executablePath).ToUpperInvariant()));
        return $"kcap-{Convert.ToHexStringLower(hash.AsSpan(0, 16))}";
    }

    public static SingleInstanceLock? AcquireForThisExecutable(TimeSpan waitForRelease, bool uninstall = false, string? link = null) =>
        Environment.ProcessPath is { } exe ? TryAcquire(NameFor(exe), waitForRelease, uninstall, link) : Unenforced;

    /// <param name="uninstall">What to ask of a copy that already holds the lock: its uninstall rather than its window.</param>
    /// <param name="link">A kcap:// link for a copy that already holds the lock to open, in place of showing its window.</param>
    public static WindowsSingleInstanceLock? TryAcquire(string name, TimeSpan wait, bool uninstall = false, string? link = null) {
        var mutex = new Mutex(false, $@"Local\{name}");
        var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.show");
        var uninstallRequest = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.uninstall");
        bool owned;
        try {
            owned = mutex.WaitOne(wait);
        } catch (AbandonedMutexException) {
            owned = true; // the previous owner died without releasing; the lock is ours now
        }
        if (owned) return new WindowsSingleInstanceLock(mutex, showRequest, uninstallRequest, $"{name}.links");

        // The running copy is a background process, which Windows forbids from taking the
        // foreground unless the process the user just started grants it.
        AllowSetForegroundWindow(AsfwAny);
        if (uninstall || link is null) {
            (uninstall ? uninstallRequest : showRequest).Set();
        } else if (!SendLink($"{name}.links", link)) {
            showRequest.Set();
            OpenOnTheWeb(link);
        }
        showRequest.Dispose();
        uninstallRequest.Dispose();
        mutex.Dispose();
        return null;
    }

    // Each connection is read on its own, so a stalled launch holds up the next one only until its read times out, and
    // links are raised in the order their launches connected, so the latest click is the one left open. A pipe that
    // cannot be created stays that way, so reception ends there: launches then show this copy and open links on the web.
    async Task ReceiveLinksAsync() {
        var delivered = Task.CompletedTask;
        var broken = false;
        while (!_closing.IsCancellationRequested) {
            NamedPipeServerStream? pipe;
            try {
                pipe = new NamedPipeServerStream(_linkPipe, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                Console.Error.WriteLine($"kcap: kcap:// links from later launches will open on the web: {ex.Message}");
                return;
            }
            try {
                await pipe.WaitForConnectionAsync(_closing.Token);
                delivered = RaiseInTurnAsync(delivered, ReadAndCloseAsync(pipe));
                pipe = null;
            } catch (OperationCanceledException) when (_closing.IsCancellationRequested) {
                return;
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                // One launch's broken connection must not stop the next one being heard, nor spin while it persists.
                broken = true;
            } finally {
                if (pipe is not null) await pipe.DisposeAsync();
            }
            if (broken) {
                broken = false;
                try {
                    await Task.Delay(BrokenConnectionPause, TimeProvider.System, _closing.Token);
                } catch (OperationCanceledException) {
                    return;
                }
            }
        }
    }

    static async Task<string?> ReadAndCloseAsync(NamedPipeServerStream pipe) {
        await using (pipe) {
            try {
                return await ReadLinkAsync(pipe);
            } catch (Exception ex) when (ex is IOException or OperationCanceledException) {
                return null;
            }
        }
    }

    async Task RaiseInTurnAsync(Task earlier, Task<string?> read) {
        var link = await read;
        await earlier;
        if (link is not null) _links.Raise(link);
    }

    static async Task<string?> ReadLinkAsync(Stream pipe) {
        var buffer = new byte[MaxLinkBytes + 1];
        var length = 0;
        while (length < buffer.Length) {
            // One deadline per read: a continuation the thread pool runs late must not cancel a read whose bytes are already here.
            using var timeout = new CancellationTokenSource(LinkTimeout, TimeProvider.System);
            var read = await pipe.ReadAsync(buffer.AsMemory(length), timeout.Token);
            if (read == 0) break;
            length += read;
        }
        return length is 0 or > MaxLinkBytes ? null : Encoding.UTF8.GetString(buffer, 0, length);
    }

    // False when the running copy does not take links: it is shown, and the link opens on the web.
    static bool SendLink(string pipeName, string link) {
        if (LinkBytes(link) is not { } bytes) return false;
        try {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect((int)LinkTimeout.TotalMilliseconds);
            pipe.Write(bytes);
            return true;
        } catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException) {
            return false;
        }
    }

    // The mutex is not released here: ownership is thread-affine and Dispose may run on another
    // thread. Process exit abandons it, which the next TryAcquire treats as free.
    public override void Dispose() {
        _closing.Cancel();
        _registration.Unregister(null);
        _uninstallRegistration.Unregister(null);
        _showRequest.Dispose();
        _uninstallRequest.Dispose();
        _mutex.Dispose();
        _closing.Dispose();
        base.Dispose();
    }

    const int AsfwAny = -1;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
