using System.Runtime.CompilerServices;
using Capacitor.Cli.Daemon.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Pty;

/// <summary>A process that ignores the graceful stop and dies only when the test calls <see cref="Die"/>, so a test
/// can look at the daemon while a stop is still terminating it.</summary>
sealed class SlowToDiePtyProcess : IPtyProcess {
    readonly TaskCompletionSource _dead = New();
    TaskCompletionSource          _killing = New();
    TaskCompletionSource          _givenUp = New();

    /// <summary>Completes once the current stop has given up on the graceful exit and is terminating the process.</summary>
    public Task Killing => _killing.Task;

    public void Die() => _dead.TrySetResult();

    /// <summary>Ends the current terminate with the process still running, as a kill that does not land does; the
    /// next stop terminates it afresh.</summary>
    public void Outlast() {
        var attempt = _givenUp;
        _killing = New();
        _givenUp = New();
        attempt.TrySetResult();
    }

    public int  Pid       => 6161;
    public bool HasExited => _dead.Task.IsCompleted;
    public int? ExitCode  => HasExited ? 0 : null;

    public ValueTask DisposeAsync() => default;
    public Task WaitForExitAsync(TimeSpan? _) => Task.CompletedTask;

    public Task TerminateAsync(TimeSpan? _) {
        var givenUp = _givenUp.Task;
        _killing.TrySetResult();

        return Task.WhenAny(_dead.Task, givenUp);
    }

#pragma warning disable CS1998
    public async IAsyncEnumerable<byte[]> ReadOutputAsync([EnumeratorCancellation] CancellationToken _ = default) {
        yield break;
    }
#pragma warning restore CS1998

    public Task WriteAsync(string _) => Task.CompletedTask;
    public Task WriteAsync(byte[] _) => Task.CompletedTask;
    public void Resize(ushort     _, ushort __) { }
    public void SendInterrupt() { }

    static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
