using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.MistralVibe;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Core.Skills;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Harness.MistralVibe;

/// <summary>
/// Asks <c>vibe-acp</c> which models a session is offered, through <c>initialize</c> and <c>session/new</c>.
/// Vibe has no list command, and its list merges built-in defaults, the account's catalog, experiment flags,
/// the user and project config and an admin filter, so only Vibe can answer. The session starts in an empty daemon-owned
/// directory, which Vibe has never trusted, so no project config applies.
///
/// <para>A probe takes too long to hold daemon startup, so the answer is stored with the stats of its
/// inputs. <see cref="ProbeAsync"/> answers from the store at once, and when the inputs have changed it
/// probes in the background and asks for a catalog refresh once the stored list changes.</para>
/// </summary>
internal sealed partial class MistralVibeModelProbe(
        MistralVibePaths paths,
        string           directory,
        TimeProvider     time,
        ILogger          logger,
        Func<string, string, (Stream Input, Stream Output, IAcpProcess Process)> start,
        Action?          requestRefresh) : IVendorModelProbe, IDisposable {
    /// <summary>vibe-acp 3.0.1 answered <c>session/new</c> 14 s after spawn when warm and 24 s cold.</summary>
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    internal static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(2);

    /// <summary>How long a failed probe's inputs are left alone. Every catalog refresh asks again, and a
    /// signed-out Vibe would otherwise be spawned on each one.</summary>
    internal static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(10);

    const int StderrLogCap = 512;

    static readonly string Vendor = HarnessId.MistralVibe.VendorId;

    readonly ReportedModelCatalog _store = new(directory);
    readonly Lock                 _gate  = new();

    bool            _running;
    bool            _rerun;
    string?         _failedKey;
    DateTimeOffset  _failedAt;
    ITimer?         _retry;

    string KeyPath          => Path.Combine(directory, $"{Vendor}.inputs");
    string WorkingDirectory => Path.Combine(directory, "cwd");

    /// <summary>The run started by the last <see cref="ProbeAsync"/> that found its inputs changed.</summary>
    internal Task Background { get; private set; } = Task.CompletedTask;

    /// <summary>Every file Vibe reads its list from that it can rewrite without the user: a session start
    /// refreshes the experiment cache, and an experiment can add a model.</summary>
    public IReadOnlyList<string> FingerprintPaths =>
        [paths.ConfigToml, paths.ModelCatalogCacheJson, paths.ExperimentCacheJson, paths.ManagedConfigCacheJson];

    public Task<IReadOnlyList<VendorModelOption>?> ProbeAsync(string cliPath, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();

        var key    = InputKey(cliPath);
        var stored = _store.Read(Vendor);
        if (stored is null || !string.Equals(ReadKey(), key, StringComparison.Ordinal)) StartBackground(cliPath, key);

        return Task.FromResult(stored);
    }

    /// <summary>The CLI and every file Vibe builds its list from, each by length and write time. The CLI
    /// is stated through its links, since an upgrade replaces the target and leaves the link alone.</summary>
    internal string InputKey(string cliPath) {
        string cli;
        try {
            cli = File.ResolveLinkTarget(cliPath, returnFinalTarget: true)?.FullName ?? cliPath;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            cli = cliPath;
        }

        var builder = new StringBuilder();
        foreach (var path in (string[])[cli, .. FingerprintPaths]) {
            var file = new FileInfo(path);
            builder.Append(path).Append('|');
            builder.Append(file.Exists
                ? string.Create(CultureInfo.InvariantCulture, $"{file.Length}|{file.LastWriteTimeUtc.Ticks}")
                : "-");
            builder.Append('\n');
        }
        return builder.ToString();
    }

    void StartBackground(string cliPath, string key) {
        lock (_gate) {
            if (_running) {
                _rerun = true;
                return;
            }
            if (key == _failedKey && time.GetUtcNow() - _failedAt < FailureBackoff) return;
            _running = true;
        }

        Background = Task.Run(() => RefreshAsync(cliPath, key), CancellationToken.None);
    }

    async Task RefreshAsync(string cliPath, string key) {
        var changed = false;
        try {
            var models = await RunAsync(() => start(cliPath, WorkingDirectory), WorkingDirectory, Deadline, time, logger, CancellationToken.None)
                .ConfigureAwait(false);

            if (models is null) {
                Fail(key);
                return;
            }

            changed = _store.Record(Vendor, models);
            // After the list, so a crash between the two re-probes rather than trusting a stale list.
            AtomicFile.Replace(KeyPath, Encoding.UTF8.GetBytes(key), OperatingSystem.IsWindows() ? null : OwnerOnly);
            if (changed) LogModels(logger, models.Count);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            LogNotKept(logger, ex);
            Fail(key);
        } finally {
            bool rerun;
            lock (_gate) {
                _running = false;
                rerun    = _rerun;
                _rerun   = false;
            }
            if (changed || rerun) requestRefresh?.Invoke();
        }
    }

    /// <summary>Holds the failed inputs back for the backoff, then asks for a refresh: while the files stay
    /// as they are, nothing else would ask again.</summary>
    void Fail(string key) {
        lock (_gate) {
            (_failedKey, _failedAt) = (key, time.GetUtcNow());
            _retry?.Dispose();
            _retry = time.CreateTimer(_ => requestRefresh?.Invoke(), null, FailureBackoff, Timeout.InfiniteTimeSpan);
        }
    }

    public void Dispose() {
        lock (_gate) _retry?.Dispose();
    }

    const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    string? ReadKey() {
        try {
            return File.ReadAllText(KeyPath, Encoding.UTF8);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    /// <summary>One <c>initialize</c> and <c>session/new</c>, and the models the session offers. Null on every
    /// failure, and when the session lists none.</summary>
    internal static async Task<IReadOnlyList<AvailableModelDto>?> RunAsync(
            Func<(Stream Input, Stream Output, IAcpProcess Process)> start, string workingDirectory,
            TimeSpan deadline, TimeProvider time, ILogger logger, CancellationToken ct) {
        using var expiry = new CancellationTokenSource(deadline, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);

        (Stream Input, Stream Output, IAcpProcess Process) child;
        try {
            Directory.CreateDirectory(workingDirectory);
            child = start();
        } catch (Exception ex) {
            LogCouldNotStart(logger, ex);
            return null;
        }

        var connection = new AcpConnection(child.Input, child.Output, logger);
        var loop       = connection.RunAsync(linked.Token);
        try {
            await connection.RequestAsync("initialize", InitializeParams, linked.Token).ConfigureAwait(false);
            var session = await connection.RequestAsync("session/new", SessionNewParams(workingDirectory), linked.Token)
                .ConfigureAwait(false);

            var models = AcpSessionModelList.Extract(session);
            if (models.Count > 0) return models;

            LogNoModels(logger, Stderr(child.Process));
            return null;
        } catch (OperationCanceledException) when (expiry.IsCancellationRequested && !ct.IsCancellationRequested) {
            LogNoAnswer(logger, deadline, Stderr(child.Process));
            return null;
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            LogFailed(logger, ex, Stderr(child.Process));
            return null;
        } finally {
            await child.Process.TerminateAsync(ExitGrace).ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
            await child.Process.DisposeAsync().ConfigureAwait(false);
            _ = loop.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }

    /// <summary>Starts <c>vibe-acp</c> as a launch does, minus everything a launch adds for its agent.</summary>
    internal static Func<string, string, (Stream Input, Stream Output, IAcpProcess Process)> RealProcess(
            BinaryProbe binaries, ILogger logger, TimeProvider time) =>
        (cliPath, workingDirectory) => {
            var psi = WindowsLaunchCommand.Apply(new ProcessStartInfo(cliPath) {
                WorkingDirectory       = workingDirectory,
                RedirectStandardInput  = true,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true,
            }, binaries);

            var process = Process.Start(psi)
                       ?? throw new InvalidOperationException($"Failed to start '{psi.FileName}'.");
            return (process.StandardInput.BaseStream, process.StandardOutput.BaseStream,
                new AcpChildProcess(process, logger, time, vendor: Vendor));
        };

    static readonly JsonElement InitializeParams = JsonSerializer.SerializeToElement(
        new InitializeParams(1, new ClientCapabilities(new FsCapabilities(ReadTextFile: false, WriteTextFile: false), Terminal: false)),
        CapacitorJsonContext.Default.InitializeParams);

    static JsonElement SessionNewParams(string workingDirectory) => JsonSerializer.SerializeToElement(
        new SessionNewParams(Cwd: workingDirectory, McpServers: []),
        CapacitorJsonContext.Default.SessionNewParams);

    static string Stderr(IAcpProcess process) =>
        process.Diagnostics is { } d ? d.Length > StderrLogCap ? d[..StderrLogCap] : d : "";

    [LoggerMessage(Level = LogLevel.Information, Message = "Mistral Vibe model probe: {Count} models kept for the model catalog")]
    static partial void LogModels(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mistral Vibe model probe: the answer could not be kept")]
    static partial void LogNotKept(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mistral Vibe model probe could not start")]
    static partial void LogCouldNotStart(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mistral Vibe model probe: session/new listed no models; stderr: {Stderr}")]
    static partial void LogNoModels(ILogger logger, string stderr);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mistral Vibe model probe: no answer within {Deadline}; stderr: {Stderr}")]
    static partial void LogNoAnswer(ILogger logger, TimeSpan deadline, string stderr);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mistral Vibe model probe failed; stderr: {Stderr}")]
    static partial void LogFailed(ILogger logger, Exception ex, string stderr);
}
