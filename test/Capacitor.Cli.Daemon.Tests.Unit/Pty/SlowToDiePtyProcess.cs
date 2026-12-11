using System.Runtime.CompilerServices;
using Capacitor.Cli.Daemon.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Pty;

/// <summary>A process that ignores the graceful stop and dies only when the test calls <see cref="Die"/>, so a test
/// can look at the daemon while a stop is still terminating it.</summary>
sealed class SlowToDiePtyProcess : IPtyProcess {
    readonly TaskCompletionSource _killing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource _dead    = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the stop has given up on the graceful exit and is terminating the process.</summary>
    public Task Killing => _killing.Task;

    public void Die() => _dead.TrySetResult();

    public int  Pid       => 6161;
    public bool HasExited => _dead.Task.IsCompleted;
    public int? ExitCode  => HasExited ? 0 : null;

    public ValueTask DisposeAsync() => default;
    public Task WaitForExitAsync(TimeSpan? _) => Task.CompletedTask;

    public Task TerminateAsync(TimeSpan? _) {
        _killing.TrySetResult();

        return _dead.Task;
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
}
