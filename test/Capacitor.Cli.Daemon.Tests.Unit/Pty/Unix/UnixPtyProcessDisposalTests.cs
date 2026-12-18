using Capacitor.Cli.Daemon.Pty.Unix;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Services;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Win32.SafeHandles;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Pty.Unix;

/// <summary>Input that reaches a <see cref="UnixPtyProcess"/> while or after it is disposed must
/// never touch the master fd once it closed: the kernel hands the lowest free number to the next
/// open, so a late write lands in whatever file took it.</summary>
[ParallelLimiter<SubprocessLimit>]
public class UnixPtyProcessDisposalTests {
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Test]
    public async Task A_write_after_dispose_does_nothing_and_never_reaches_the_reused_fd() {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;

        using var spawner = new UnixSpawnerThread();
        var       proc    = Spawn(spawner, IdleReader.Command, IdleReader.Args);
        var       fd      = proc.MasterFdForTest;

        await proc.DisposeAsync().AsTask().WaitAsync(Bound);

        using var reuse = new FdReuse(fd);

        await proc.WriteAsync("late").WaitAsync(Bound);
        proc.Resize(80, 24);

        await Assert.That(reuse.WrittenBytes).IsEqualTo(0L);
    }

    [Test]
    public async Task Writes_racing_dispose_never_reach_the_reused_fd() {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;

        using var spawner = new UnixSpawnerThread();
        var       proc    = Spawn(spawner, IdleReader.Command, IdleReader.Args);
        var       fd      = proc.MasterFdForTest;

        using var stop = new CancellationTokenSource();
        var writer = Task.Run(async () => {
                // Bounded so the unread echo can never fill the PTY and park a write.
                for (var i = 0; i < 400 && !stop.IsCancellationRequested; i++) {
                    await proc.WriteAsync("x");
                    await Task.Delay(1);
                }
            }
        );

        await Task.Delay(20);
        await proc.DisposeAsync().AsTask().WaitAsync(Bound);

        using var reuse = new FdReuse(fd);
        await Task.Delay(50);
        await stop.CancelAsync();
        await writer.WaitAsync(Bound);

        await Assert.That(reuse.WrittenBytes).IsEqualTo(0L);
    }

    /// <summary>A write that took the fd before disposal and reaches write(2) only after the child is
    /// gone completes quietly, like a write after dispose, and its deferred close still frees the fd
    /// without a byte reaching the next file to take the number.</summary>
    [Test]
    public async Task A_write_held_across_dispose_completes_quietly() {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;

        using var spawner = new UnixSpawnerThread();
        var       proc    = Spawn(spawner, IdleReader.Command, IdleReader.Args);
        var       fd      = proc.MasterFdForTest;

        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var disposed = new ManualResetEventSlim();
        proc.BeforeMasterWriteForTest = () => {
            holding.TrySetResult();
            disposed.Wait(Bound);
        };

        var write = proc.WriteAsync("x");
        await holding.Task.WaitAsync(Bound);

        await proc.DisposeAsync().AsTask().WaitAsync(Bound);
        var exited = proc.HasExited;
        disposed.Set();

        await write.WaitAsync(Bound);

        using var reuse = new FdReuse(fd);

        await Assert.That(exited).IsTrue();
        await Assert.That(reuse.WrittenBytes).IsEqualTo(0L);
    }

    /// <summary>Only disposal makes a failed write quiet: on a live PTY the caller still sees it.</summary>
    [Test]
    public async Task A_failed_write_on_a_live_pty_still_throws() {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;

        using var spawner = new UnixSpawnerThread();
        var       proc    = Spawn(spawner, IdleReader.Command, IdleReader.Args);

        try {
            proc.BeforeMasterWriteForTest = () => throw new IOException("injected");

            await Assert.That(() => proc.WriteAsync("x").WaitAsync(Bound)).Throws<IOException>();
        } finally {
            await proc.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }

    /// <summary>When the process cannot be built around a spawned master, the fd is closed once: a
    /// second close from the orphaned handle's finalizer would hit whatever file reused the number.</summary>
    [Test]
    public async Task A_failed_adoption_leaves_the_reused_fd_open() {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;

        using var tmp   = new TempDir();
        var       stand = File.OpenHandle(tmp.CreateFile("master.bin"), FileMode.Open, FileAccess.Write);
        var       fd    = (int)stand.DangerousGetHandle();
        stand.SetHandleAsInvalid(); // the fd is Adopt's to close now

        await Assert.That(() => UnixPtyProcess.Adopt<object>(fd, pid: 0, _ => throw new InvalidOperationException()))
            .Throws<InvalidOperationException>();

        using var reuse = new FdReuse(fd);

        GC.Collect();
        GC.WaitForPendingFinalizers();

        if (reuse.Taker is null) return; // another thread took the number: nothing to prove

        var written = UnixPtyInterop.write(fd, "ok"u8.ToArray(), 2);
        if (written < 0) reuse.Taker.SetHandleAsInvalid(); // closed under it: disposing it would close a third file

        await Assert.That(written).IsEqualTo(2);
        await Assert.That(reuse.WrittenBytes).IsEqualTo(2L);
    }

    /// <summary>A leader that outlives its disposal is still reaped once it exits: nothing else reaps it, and its
    /// zombie would hold its pid for the daemon's lifetime. On macOS a session leader's exit waits for its terminal's
    /// output to drain, so stopping that output (^S) holds the exit past any terminate, and closing the master at the
    /// end of the disposal releases it.</summary>
    [Test, RunOn(OS.MacOs)]
    public async Task A_leader_that_outlives_its_disposal_is_reaped_once_it_exits() {
        var       time    = new FakeTimeProvider();
        using var spawner = new UnixSpawnerThread();
        var proc = UnixPtyProcess.Spawn(
            spawner, "/bin/sh",
            ["-c", "echo \"CHILD:$$:DONE\"; sleep 0.5; while :; do echo 'output held by flow control'; done"],
            AppContext.BaseDirectory, time);
        var pid = proc.Pid;

        // A thread of its own: the disposal's terminate owes about a hundred clock steps, and each delay it waits on
        // completes inside Advance and runs on there, so a starved pool cannot stretch them past the bound.
        using var stopClock = new CancellationTokenSource();
        var clock = new Thread(() => {
            while (!stopClock.IsCancellationRequested) {
                time.Advance(TimeSpan.FromMilliseconds(100));
                Thread.Sleep(1);
            }
        }) { IsBackground = true, Name = "fake-clock" };
        clock.Start();
        try {
            await ReadUntilAsync(proc, $"CHILD:{pid}:DONE");
            await proc.WriteAsync("\u0013");
            await Task.Delay(TimeSpan.FromSeconds(1));

            await proc.TerminateAsync(TimeSpan.FromMilliseconds(500));
            // The exit is held past the kill, or nothing here happens after the disposal.
            await Assert.That(proc.HasExited).IsFalse();

            await proc.DisposeAsync().AsTask().WaitAsync(Bound);

            // Seen to exit and no longer a zombie is reaped. The unreaped child pins its pid until then.
            await WaitHarness.SpinUntilAsync(() => proc.HasExited && !ProcessIdentity.IsZombie(pid), Bound);
        } finally {
            await proc.DisposeAsync();
            await stopClock.CancelAsync();
            clock.Join();
        }
    }

    static async Task ReadUntilAsync(UnixPtyProcess proc, string marker) {
        using var cts    = new CancellationTokenSource(Bound);
        var       output = new System.Text.StringBuilder();

        await foreach (var chunk in proc.ReadOutputAsync(cts.Token)) {
            output.Append(System.Text.Encoding.UTF8.GetString(chunk));
            if (output.ToString().Contains(marker, StringComparison.Ordinal)) return;
        }
    }

    static UnixPtyProcess Spawn(UnixSpawnerThread spawner, string command, params string[] args)
        => UnixPtyProcess.Spawn(spawner, command, args, AppContext.BaseDirectory, TimeProvider.System);

    /// <summary>Opens files until one is given <c>fd</c>. If another thread takes the number first
    /// the test proves less, never fails: <see cref="WrittenBytes"/> stays 0 either way.</summary>
    sealed class FdReuse : IDisposable {
        readonly TempDir              _tmp     = new("fd-reuse");
        readonly List<SafeFileHandle> _handles = [];
        readonly string?              _path;

        public FdReuse(int fd) {
            for (var i = 0; i < 32 && _path is null; i++) {
                var path   = _tmp.PathTo($"{i}.bin");
                var handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write);
                _handles.Add(handle);

                if ((int)handle.DangerousGetHandle() != fd) continue;

                _path = path;
                Taker = handle;
            }
        }

        /// <summary>The handle that was given <c>fd</c>, if one was.</summary>
        public SafeFileHandle? Taker { get; }

        public long WrittenBytes => _path is null ? 0 : new FileInfo(_path).Length;

        public void Dispose() {
            foreach (var handle in _handles) handle.Dispose();

            _tmp.Dispose();
        }
    }
}
