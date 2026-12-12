using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Harness.Claude;

/// <summary>
/// A hosted Claude agent run as <c>claude</c> in stream-json mode: prompts go in as user turns on stdin,
/// and permission requests arrive as <c>can_use_tool</c> control requests. There is no terminal, so
/// the runtime emits no output bytes. It owns the child's lifetime through <see cref="AcpChildProcess"/>,
/// whose tree kill is the daemon's one way to stop a process.
/// </summary>
internal sealed class ClaudeStreamJsonHostedAgentRuntime : IHostedAgentRuntime {
    /// <summary>The transport label the server validates a stream-json registration against.</summary>
    public const string Transport = "stream-json";

    /// <summary>The argv for an interactive stream-json session. The prompt is never on it: it arrives as the first user turn.</summary>
    public static readonly string[] Arguments = [
        "--input-format", "stream-json",
        "--output-format", "stream-json",
        "--verbose",
        "--permission-prompt-tool", "stdio",
        "--permission-mode", "default",
    ];

    readonly AcpChildProcess _child;
    readonly ClaudeStreamJsonConnection _connection;
    readonly ILogger _logger;
    readonly CancellationTokenSource _readCts = new();
    readonly TaskCompletionSource _terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task? _readLoop;
    int _disposed;

    ClaudeStreamJsonHostedAgentRuntime(AcpChildProcess child, ClaudeStreamJsonConnection connection, ILogger logger) {
        _child      = child;
        _connection = connection;
        _logger     = logger;
        _ = child.WaitForExitAsync().ContinueWith(_ => _terminal.TrySetResult(), TaskScheduler.Default);
    }

    /// <summary>Starts <paramref name="executable"/> with <paramref name="arguments"/> in <paramref name="workingDirectory"/>
    /// and begins reading its frames.</summary>
    public static ClaudeStreamJsonHostedAgentRuntime Start(
            string executable, IReadOnlyList<string> arguments, string workingDirectory, TimeProvider time, ILogger logger) {
        var psi = new ProcessStartInfo(executable, arguments) {
            WorkingDirectory       = workingDirectory,
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
        };
        var process = Process.Start(psi) ?? throw new InvalidOperationException($"{executable} did not start.");
        var child   = new AcpChildProcess(process, logger, time, vendor: "claude");
        var connection = new ClaudeStreamJsonConnection(process.StandardInput.BaseStream, process.StandardOutput.BaseStream, logger);
        var runtime = new ClaudeStreamJsonHostedAgentRuntime(child, connection, logger);
        runtime._readLoop = connection.RunAsync(runtime._readCts.Token);
        return runtime;
    }

    /// <summary>Answers a <c>can_use_tool</c> request. Unset, every request is denied.</summary>
    public Func<ClaudeToolPermissionRequest, CancellationToken, Task<ClaudeToolPermissionDecision>>? OnCanUseTool {
        get => _connection.OnCanUseTool;
        set => _connection.OnCanUseTool = value;
    }

    /// <summary>Every stream-json frame that is not a control frame.</summary>
    public Action<JsonNode>? OnMessage {
        get => _connection.OnMessage;
        set => _connection.OnMessage = value;
    }

    public string Vendor => "claude";

    public string RuntimeTransport => Transport;

    public int Pid => _child.Pid;

    public bool HasExited => _child.HasExited;

    public int? ExitCode => _child.ExitCode;

    public bool EmitsTerminalOutput => false;

    /// <summary>Completes only once the runtime is terminal, never on its own. The orchestrator treats this
    /// enumerable's completion as the finalize trigger, so an early <c>yield break</c> would end a live agent.</summary>
    public async IAsyncEnumerable<byte[]> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default) {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = ct.Register(() => cancelled.TrySetResult());
        await Task.WhenAny(_terminal.Task, cancelled.Task);
        yield break;
    }

    public Task SendUserInputAsync(string text) => _connection.SendUserTurnAsync(text, CancellationToken.None);

    /// <summary>There is no terminal to send keys to.</summary>
    public Task SendSpecialKeyAsync(string key) => Task.CompletedTask;

    /// <summary>There is no terminal to send bytes to.</summary>
    public Task SendRawInputAsync(byte[] data) => Task.CompletedTask;

    /// <summary>There is no terminal to resize.</summary>
    public void Resize(ushort cols, ushort rows) { }

    /// <summary>Closing stdin ends the CLI after its current turn. Best-effort: <see cref="TerminateAsync"/> is the fallback.</summary>
    public async Task RequestGracefulStopAsync() {
        try {
            await _connection.CloseInputAsync();
        } catch (Exception ex) {
            _logger.LogDebug(ex, "claude stream-json: closing stdin during graceful stop failed; falling through to terminate.");
        }
    }

    public Task WaitForExitAsync(TimeSpan? timeout = null) => _child.WaitForExitAsync(timeout);

    public Task TerminateAsync(TimeSpan? timeout = null) => _child.TerminateAsync(timeout);

    public async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        await _readCts.CancelAsync();
        // Disposing the child closes its pipes, which is what unblocks a read that cancellation alone cannot.
        await _child.DisposeAsync();
        if (_readLoop is not null) {
            try {
                await _readLoop;
            } catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
        }
        await _connection.DisposeAsync();
        _readCts.Dispose();
    }
}
