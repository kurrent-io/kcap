using System.Text.Json.Nodes;
using Capacitor.Cli.Daemon.Harness.Claude;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Claude;

/// <summary>
/// The runtime over a real child process. <c>cat</c> stands in for the CLI: it echoes every stdin line to
/// stdout, so a user turn comes back as a frame, and it exits on end of input the way a stopped CLI does.
/// </summary>
[ParallelLimiter<SubprocessLimit>]
public class ClaudeStreamJsonHostedAgentRuntimeTests {
    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    static ClaudeStreamJsonHostedAgentRuntime StartCat(string cwd) =>
        ClaudeStreamJsonHostedAgentRuntime.Start("/bin/cat", [], cwd, TimeProvider.System, NullLogger.Instance);

    [Test]
    public async Task A_user_turn_reaches_the_child_and_comes_back_as_a_frame() {
        Skip.Unless(!OperatingSystem.IsWindows(), "needs /bin/cat");
        using var cwd = new TempDir();
        await using var runtime = StartCat(cwd.Path);
        var seen = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.OnMessage = frame => seen.TrySetResult(frame);

        await runtime.SendUserInputAsync("Reply with: pong");

        var echoed = (await seen.Task.WaitAsync(HangGuard)).AsObject();
        await Assert.That(echoed["type"]!.GetValue<string>()).IsEqualTo("user");
        await Assert.That(echoed["message"]!["content"]![0]!["text"]!.GetValue<string>()).IsEqualTo("Reply with: pong");
    }

    [Test]
    public async Task Closing_input_ends_the_child_and_the_runtime_reports_it_exited() {
        Skip.Unless(!OperatingSystem.IsWindows(), "needs /bin/cat");
        using var cwd = new TempDir();
        await using var runtime = StartCat(cwd.Path);
        await Assert.That(runtime.HasExited).IsFalse();

        await runtime.RequestGracefulStopAsync();
        await runtime.WaitForExitAsync(HangGuard);

        await Assert.That(runtime.HasExited).IsTrue();
        await Assert.That(runtime.ExitCode).IsEqualTo(0);
    }

    [Test]
    public async Task ReadOutputAsync_stays_open_while_the_child_runs_and_ends_once_it_is_terminal() {
        Skip.Unless(!OperatingSystem.IsWindows(), "needs /bin/cat");
        using var cwd = new TempDir();
        await using var runtime = StartCat(cwd.Path);

        var drained = Task.Run(async () => {
            await foreach (var _ in runtime.ReadOutputAsync()) { }
        });
        await Task.Delay(200);
        await Assert.That(drained.IsCompleted).IsFalse();

        await runtime.TerminateAsync(HangGuard);
        await drained.WaitAsync(HangGuard);
    }

    [Test]
    public async Task The_runtime_advertises_the_stream_json_transport_and_no_terminal_output() {
        Skip.Unless(!OperatingSystem.IsWindows(), "needs /bin/cat");
        using var cwd = new TempDir();
        await using var runtime = StartCat(cwd.Path);

        await Assert.That(runtime.RuntimeTransport).IsEqualTo("stream-json");
        await Assert.That(runtime.EmitsTerminalOutput).IsFalse();
        await Assert.That(runtime.Vendor).IsEqualTo("claude");
    }
}
