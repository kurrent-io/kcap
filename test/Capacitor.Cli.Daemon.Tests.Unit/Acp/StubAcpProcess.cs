using Capacitor.Cli.Daemon.Acp;

namespace Capacitor.Cli.Daemon.Tests.Unit.Acp;

/// <summary>A child that is alive until terminated, for a factory test whose peer is a <see cref="FakeAcpAgent"/>.</summary>
sealed class StubAcpProcess : IAcpProcess {
    readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int  Pid       => 4242;
    public bool HasExited { get; private set; }
    public int? ExitCode  { get; private set; }
    public Task WaitForExitAsync(TimeSpan? timeout = null) => _exited.Task;

    public Task TerminateAsync(TimeSpan? timeout = null) {
        HasExited = true;
        ExitCode  = 0;
        _exited.TrySetResult();

        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
