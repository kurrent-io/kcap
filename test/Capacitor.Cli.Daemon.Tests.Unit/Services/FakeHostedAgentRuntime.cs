using System.Runtime.CompilerServices;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.GroupChats;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>No-op <see cref="IHostedAgentRuntime"/> returned by <see cref="SpyHostedAgentRuntimeFactory"/>
/// so the orchestrator's post-launch RegisterAgentAsync/ReadAgentOutputAsync run against a
/// harmless stand-in instead of a real PTY or ACP connection. <see cref="ReadOutputAsync"/>
/// blocks until <see cref="ExitGate"/> is released (or <c>ct</c> cancels) rather than completing
/// immediately, mirroring the real ACP runtime's "stay open until the process exits" contract —
/// this lets Fix B/E tests observe orchestrator state (e.g. Status flips to "Running")
/// WHILE the agent is still live, before ever driving it to completion.</summary>
sealed class FakeHostedAgentRuntime(string vendor, bool emitsTerminalOutput) : IHostedAgentRuntime {
    public string Vendor              => vendor;
    public int    Pid                 { get; init; }
    public string? StartIdentity      { get; init; }
    public bool   HasExited           => ExitGate.Task.IsCompleted;
    public int?   ExitCode            { get; init; } = 0;
    public bool   EmitsTerminalOutput => emitsTerminalOutput;

    /// <summary>Released by a test to simulate the hosted process exiting.</summary>
    public TaskCompletionSource ExitGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async IAsyncEnumerable<byte[]> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default) {
        var             ctTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var reg   = ct.Register(() => ctTcs.TrySetResult());
        await Task.WhenAny(ExitGate.Task, ctTcs.Task).ConfigureAwait(false);

        yield break;
    }

    public List<string> UserInputs { get; } = [];

    public Task SendUserInputAsync(string text) {
        lock (UserInputs) UserInputs.Add(text);

        return Task.CompletedTask;
    }

    /// <summary>What reached <see cref="SendOwnerInputAsync"/>, which also counts in <see cref="UserInputs"/></summary>
    public List<string> OwnerInputs { get; } = [];

    public Task SendOwnerInputAsync(string text) {
        lock (OwnerInputs) OwnerInputs.Add(text);

        return SendUserInputAsync(text);
    }
    public List<string> SpecialKeys { get; } = [];

    public Task SendSpecialKeyAsync(string key) {
        lock (SpecialKeys) SpecialKeys.Add(key);

        return Task.CompletedTask;
    }

    public List<byte[]> RawInputs       { get; } = [];
    public bool         ThrowOnRawInput { get; init; }

    public Task SendRawInputAsync(byte[] data) {
        if (ThrowOnRawInput) throw new NotSupportedException("no raw-input surface");

        lock (RawInputs) RawInputs.Add(data);

        return Task.CompletedTask;
    }

    public void Resize(ushort              cols, ushort rows) { }

    /// <summary>When set, a posture change applies to the running process; otherwise it needs a relaunch.</summary>
    public bool AppliesPostureLive { get; init; }

    public List<string> PostureCalls { get; } = [];

    public ValueTask<string> SetPostureAsync(string posture, CancellationToken ct) {
        lock (PostureCalls) PostureCalls.Add(posture);

        return ValueTask.FromResult(AppliesPostureLive ? AgentPostureOutcomes.Applied : AgentPostureOutcomes.RelaunchRequired);
    }

    /// <summary>The order the graceful-stop and terminate calls arrived in.</summary>
    public List<string> StopCalls { get; } = [];

    /// <summary>When set, the process exits only when terminated or released through <see cref="ExitGate"/>, and a
    /// graceful stop does not return before it exits, like a child that has stopped reading its terminal.</summary>
    public bool NeverExitsOnItsOwn { get; init; }

    public bool RequiresSourceClaimBeforeFirstTurn { get; init; }

    public bool LostWorkAtResume { get; init; }

    /// <summary>Cleared by a graceful stop, as a real runtime's interrupt ends the turn.</summary>
    public string? InFlightTurnId { get; set; }

    public Task RequestGracefulStopAsync() {
        InFlightTurnId = null;
        lock (StopCalls) StopCalls.Add("graceful");

        return NeverExitsOnItsOwn ? ExitGate.Task : Task.CompletedTask;
    }

    public async Task WaitForExitAsync(TimeSpan? timeout = null) {
        if (NeverExitsOnItsOwn) await ExitGate.Task.FinishedWithinAsync(timeout ?? Timeout.InfiniteTimeSpan, TimeProvider.System);
    }

    /// <summary>When set, the process survives even a terminate, like one the daemon cannot kill.</summary>
    public bool IgnoresTerminate { get; init; }

    /// <summary>When set, the first terminate ends the process at once but returns only once this completes, so the
    /// exit is handled before the kill that caused it is confirmed.</summary>
    public Task? TerminateHold { get; init; }

    int _terminates;

    public Task TerminateAsync(TimeSpan? timeout = null) {
        lock (StopCalls) StopCalls.Add("terminate");
        if (!IgnoresTerminate) ExitGate.TrySetResult();

        return TerminateHold is { } hold && Interlocked.Increment(ref _terminates) == 1 ? hold : Task.CompletedTask;
    }

    /// <summary>When set, disposal marks the runtime exited whatever its process does, as an ACP runtime's does.</summary>
    public bool ExitsOnDispose { get; init; }

    public ValueTask DisposeAsync() {
        if (ExitsOnDispose) ExitGate.TrySetResult();

        return default;
    }
}
