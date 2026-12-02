using Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.Engine;

/// <summary>An engine process whose liveness the test sets; every termination is appended to <see cref="Log"/>.</summary>
internal sealed class FakeEngineProcess(List<string>? log = null, int pid = 4242) : ILanguageServerProcess {
    public List<string> Log { get; } = log ?? [];

    public int  Pid          => pid;
    public bool HasExited    { get; set; }
    public int? ExitCode     { get; set; }
    public int  Terminations { get; private set; }

    /// <summary>A process a terminate does not end, as a tree whose kill did not land.</summary>
    public bool SurvivesTerminate { get; set; }

    public string LogTail(int maxBytes) => "";

    public Task TerminateAsync(TimeSpan? timeout = null) {
        lock (Log) Log.Add("terminate");
        Terminations++;
        if (SurvivesTerminate) return Task.CompletedTask;

        HasExited = true;
        ExitCode ??= 137;

        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
