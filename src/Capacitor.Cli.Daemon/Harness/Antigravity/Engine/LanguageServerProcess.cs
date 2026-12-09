using System.Diagnostics;
using System.Text;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Antigravity;

namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

internal sealed class LanguageServerProcess : ILanguageServerProcess {
    static readonly TimeSpan DefaultTerminateWait = TimeSpan.FromSeconds(5);

    readonly Process _process;
    readonly string  _logPath;
    readonly Task    _pumps;

    LanguageServerProcess(Process process, string logPath, Task pumps) {
        _process = process;
        _logPath = logPath;
        _pumps   = pumps;
        Pid      = process.Id;
    }

    public int Pid { get; }

    public bool HasExited {
        get {
            try { return _process.HasExited; } catch (InvalidOperationException) { return true; }
        }
    }

    public int? ExitCode {
        get {
            try { return _process.HasExited ? _process.ExitCode : null; } catch (InvalidOperationException) { return null; }
        }
    }

    /// <summary>Stdin stays open for the engine's life: closing it is what tells the engine to stop.</summary>
    public static LanguageServerProcess Start(
            AntigravityAppEngine        engine,
            string                      home,
            int                         port,
            string                      csrf,
            IDictionary<string, string?> env
        ) {
        var psi = new ProcessStartInfo(engine.BinaryPath) {
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            WorkingDirectory       = home
        };

        string[] args = [
            "--standalone",
            "--override_ide_name", "antigravity",
            "--subclient_type", "hub",
            "--override_ide_version", engine.AppVersion,
            "--override_user_agent_name", "antigravity",
            "--https_server_port", "0",
            "--http_server_port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--csrf_token", csrf,
            "--gemini_dir", Path.Combine(home, ".gemini"),
            "--exit_on_stdin_close",
            "--api_server_url", "https://generativelanguage.googleapis.com",
            "--cloud_code_endpoint", "https://daily-cloudcode-pa.googleapis.com"
        ];

        foreach (var arg in args) psi.ArgumentList.Add(arg);

        foreach (var (key, value) in env) {
            if (value is null) psi.Environment.Remove(key);
            else psi.Environment[key] = value;
        }

        var logPath = Path.Combine(home, "engine.log");
        var log = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        Process process;

        try {
            process = ChildProcessLauncher.Start(psi)
             ?? throw new InvalidOperationException($"antigravity_app_engine_spawn_failed: '{engine.BinaryPath}' did not start.");
        } catch {
            log.Dispose();

            throw;
        }

        var gate  = new object();
        var pumps = Task.WhenAll(Pump(process.StandardOutput, log, gate), Pump(process.StandardError, log, gate))
            .ContinueWith(_ => log.Dispose(), TaskScheduler.Default);

        return new LanguageServerProcess(process, logPath, pumps);
    }

    public string LogTail(int maxBytes) {
        try {
            using var file = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = (int)Math.Min(file.Length, maxBytes);
            file.Seek(-length, SeekOrigin.End);
            var buffer = new byte[length];
            file.ReadExactly(buffer);

            return Encoding.UTF8.GetString(buffer);
        } catch (IOException) {
            return "";
        }
    }

    public async Task TerminateAsync(TimeSpan? timeout = null) {
        ProcessTree.Kill(_process);

        using var cts = new CancellationTokenSource(timeout ?? DefaultTerminateWait, TimeProvider.System);

        try { await _process.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { /* kill was sent; nothing more to wait for */ }
    }

    public async ValueTask DisposeAsync() {
        await TerminateAsync();
        await _pumps.WaitAsync(DefaultTerminateWait, TimeProvider.System, CancellationToken.None).ContinueWith(_ => { }, TaskScheduler.Default);
        _process.Dispose();
    }

    /// <summary>A log write failure drops the output but keeps reading: an undrained pipe would block the engine.</summary>
    static async Task Pump(StreamReader reader, FileStream log, object gate) {
        var  buffer   = new char[4096];
        bool logAlive = true;

        try {
            int read;

            while ((read = await reader.ReadAsync(buffer)) > 0) {
                if (!logAlive) continue;

                var bytes = Encoding.UTF8.GetBytes(buffer, 0, read);

                try {
                    lock (gate) {
                        log.Write(bytes);
                        log.Flush();
                    }
                } catch (Exception ex) when (ex is IOException or ObjectDisposedException) {
                    logAlive = false;
                }
            }
        } catch (IOException) { /* pipe closed with the process */ }
    }
}
