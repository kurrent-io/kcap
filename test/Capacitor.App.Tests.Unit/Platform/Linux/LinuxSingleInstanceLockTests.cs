using System.Net.Sockets;
using TUnit.Core.Enums;
using Capacitor.App.Platform.Linux;

namespace Capacitor.App.Tests.Unit.Platform.Linux;

/// Windows has its own lock and never runs this one.
[ExcludeOn(OS.Windows)]
public class LinuxSingleInstanceLockTests {
    [TempDir("short")] public required TempDir Tmp { get; init; }

    LinuxSingleInstanceLock? Acquire(TimeSpan wait) =>
        LinuxSingleInstanceLock.Acquire(Tmp.Path, wait, TimeProvider.System, pid => throw new InvalidOperationException($"ended {pid}"));

    [Test]
    public async Task A_second_launch_is_refused_and_brings_the_running_copy_forward() {
        using var first = Acquire(TimeSpan.Zero)!;
        var shown = new TaskCompletionSource();
        first.ShowRequested += () => shown.TrySetResult();

        await Assert.That(Acquire(TimeSpan.Zero)).IsNull();
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task A_second_launch_with_a_link_hands_the_link_to_the_running_copy_instead_of_showing_it() {
        using var first = Acquire(TimeSpan.Zero)!;
        var shown = false;
        first.ShowRequested += () => shown = true;
        var opened = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.LinkRequested += link => opened.TrySetResult(link);
        const string link = "kcap://sessions/s1?server=https%3A%2F%2Facme.kcap.ai";

        var untaken = new List<string>();

        var second = LinuxSingleInstanceLock.Acquire(Tmp.Path, TimeSpan.Zero, TimeProvider.System,
            pid => throw new InvalidOperationException($"ended {pid}"), link, untaken.Add);

        await Assert.That(second).IsNull();
        await Assert.That(await opened.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(link);
        await Assert.That(shown).IsFalse();
        await Assert.That(untaken).IsEmpty();
    }

    /// A copy too old to read links answers and closes; the launch then opens the link on the web itself.
    [Test]
    public async Task A_link_a_running_copy_does_not_confirm_goes_to_the_web() {
        await using var held = new FileStream(Tmp.PathTo("kcap-app.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var older = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        older.Bind(new UnixDomainSocketEndPoint(Tmp.PathTo("kcap-app.sock")));
        older.Listen();
        var answered = Task.Run(async () => {
            using var client = await older.AcceptAsync();
            await client.SendAsync(new byte[] { 1 });
        });
        var untaken = new List<string>();
        const string link = "kcap://sessions/s1?server=https%3A%2F%2Facme.kcap.ai";

        var second = LinuxSingleInstanceLock.Acquire(Tmp.Path, TimeSpan.Zero, TimeProvider.System,
            pid => throw new InvalidOperationException($"ended {pid}"), link, untaken.Add);
        await answered;

        await Assert.That(second).IsNull();
        await Assert.That(untaken).IsEquivalentTo([link]);
    }

    [Test]
    public async Task A_link_too_long_for_the_running_copy_goes_to_the_web_instead() {
        using var first = Acquire(TimeSpan.Zero)!;
        var opened = new List<string>();
        first.LinkRequested += opened.Add;
        var untaken = new List<string>();
        var link = $"kcap://sessions/{new string('a', 9000)}?server=https%3A%2F%2Facme.kcap.ai";

        LinuxSingleInstanceLock.Acquire(Tmp.Path, TimeSpan.Zero, TimeProvider.System, pid => throw new InvalidOperationException($"ended {pid}"), link, untaken.Add);
        await Task.Delay(300);

        await Assert.That(untaken).IsEquivalentTo([link]);
        await Assert.That(opened).IsEmpty();
    }

    /// The running copy can hear a link before the app has subscribed to it.
    [Test]
    public async Task A_link_that_arrives_before_anyone_listens_is_kept_for_the_first_listener() {
        using var first = Acquire(TimeSpan.Zero)!;
        const string link = "kcap://agents/a1?server=https%3A%2F%2Facme.kcap.ai";

        LinuxSingleInstanceLock.Acquire(Tmp.Path, TimeSpan.Zero, TimeProvider.System, pid => throw new InvalidOperationException($"ended {pid}"), link);
        await Task.Delay(500);
        var opened = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.LinkRequested += l => opened.TrySetResult(l);

        await Assert.That(await opened.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(link);
    }

    /// A holder that never listens stands in for a suspended copy; ending it releases its lock.
    [Test, RunOn(OS.Linux)]
    public async Task A_holder_that_never_answers_is_ended_and_its_lock_taken() {
        var held = new FileStream(Tmp.PathTo("kcap-app.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var silent = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        silent.Bind(new UnixDomainSocketEndPoint(Tmp.PathTo("kcap-app.sock")));
        silent.Listen();
        int? ended = null;

        using var second = LinuxSingleInstanceLock.Acquire(Tmp.Path, TimeSpan.Zero, TimeProvider.System, pid => {
            ended = pid;
            held.Dispose();
        });

        await Assert.That(ended).IsEqualTo(Environment.ProcessId);
        await Assert.That(second).IsNotNull();
    }

    [Test]
    public async Task A_relaunched_copy_waits_for_the_old_one_to_release_its_lock() {
        var first = Acquire(TimeSpan.Zero)!;
        var waiting = Task.Run(() => Acquire(TimeSpan.FromSeconds(10)));
        await Task.Delay(300);
        await Assert.That(waiting.IsCompleted).IsFalse();

        first.Dispose();
        using var second = await waiting;

        await Assert.That(second).IsNotNull();
    }

    [Test]
    public async Task A_socket_left_by_a_crashed_copy_does_not_block_the_next_launch() {
        Tmp.CreateFile("kcap-app.sock", "");

        using var instance = Acquire(TimeSpan.Zero);

        await Assert.That(instance).IsNotNull();
    }

    [Test]
    public async Task A_directory_too_deep_for_a_unix_socket_cannot_host_the_lock() {
        await Assert.That(LinuxSingleInstanceLock.FitsIn("/run/user/1000")).IsTrue();
        await Assert.That(LinuxSingleInstanceLock.FitsIn("/" + new string('d', 100))).IsFalse();
    }
}
