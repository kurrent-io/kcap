using System.Text.Json;

namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

internal static class LanguageServerStartup {
    /// <summary>A turn sent sooner on a brand-new data folder stalled with no error; three seconds cured every spike run.</summary>
    internal static readonly TimeSpan FreshFolderSettle = TimeSpan.FromSeconds(3);

    internal static readonly TimeSpan McpWait = TimeSpan.FromSeconds(15);

    static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    const int LogTailBytes = 8192;

    const string Unsupported = "antigravity_app_engine_unsupported";

    static readonly JsonElement Empty = JsonElement.Parse("{}");

    internal static async Task WaitReadyAsync(
            ILanguageServerProcess      proc,
            string                      appVersion,
            ILanguageServerClient       client,
            IReadOnlyCollection<string> mcpServers,
            TimeProvider                time,
            TimeSpan                    deadline,
            CancellationToken           ct
        ) {
        var end = time.GetUtcNow() + deadline;

        // Each call is bounded by the poll's own limit: an engine that accepts a connection and never answers
        // would otherwise hold the launch past its deadline. Running out of time, mid-call or between calls, is the
        // poll's own timeout, so its failure keeps the reason that poll names.
        async Task<T> Poll<T>(
                Func<ILanguageServerClient, CancellationToken, Task<T>> call, Func<T, bool> done,
                Func<T, Exception?> fail, DateTimeOffset limit, Func<Exception> timedOut) {
            while (true) {
                ct.ThrowIfCancellationRequested();
                ThrowIfExited(proc, appVersion);
                if (time.GetUtcNow() >= limit) throw timedOut();

                try {
                    using var bound  = new CancellationTokenSource(Remaining(limit), time);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
                    var value = await call(client, linked.Token);

                    if (fail(value) is { } failure) throw failure;
                    if (done(value)) return value;
                } catch (LanguageServerRpcException ex) {
                    throw Rpc(ex, proc, appVersion);
                } catch (HttpRequestException) {
                    // Port not listening yet.
                } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                    ThrowIfExited(proc, appVersion);
                    throw timedOut();
                }

                if (time.GetUtcNow() >= limit) throw timedOut();

                await Task.Delay(PollInterval, time, ct);
            }
        }

        TimeSpan Remaining(DateTimeOffset limit) {
            var left = limit - time.GetUtcNow();

            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        Exception NoAnswer(string method) => new AppEngineLaunchException(
            Unsupported,
            "The Antigravity app's engine did not become ready",
            $"App version: {appVersion}; method={method}; the engine never answered before the deadline.{Environment.NewLine}{proc.LogTail(LogTailBytes)}"
        );

        await Poll((c, t) => c.CallAsync("GetStatus", Empty, t), _ => true, _ => null, end, () => NoAnswer("GetStatus"));

        await Poll((c, t) => c.GetAuthStatusAsync(t),
            valid => valid,
            valid => valid
                ? null
                : new AppEngineLaunchException(
                    "antigravity_app_engine_auth_unavailable",
                    "Antigravity is installed but not signed in on this machine. Open the Antigravity app and sign in, then start the agent again",
                    $"App version: {appVersion}; method=GetAuthStatus; the engine reported no valid sign-in.{Environment.NewLine}{proc.LogTail(LogTailBytes)}"
                ),
            end,
            () => NoAnswer("GetAuthStatus")
        );

        await Poll((c, t) => c.GetModelCatalogAsync(t),
            models => models.Count > 0,
            _ => null,
            end,
            () => new AppEngineLaunchException(
                Unsupported,
                "The Antigravity app's engine reported no models",
                $"App version: {appVersion}; method=GetCascadeModelConfigData; the model catalog was empty at the deadline.{Environment.NewLine}{proc.LogTail(LogTailBytes)}"
            )
        );

        await Task.Delay(FreshFolderSettle, time, ct);

        ThrowIfExited(proc, appVersion);

        if (mcpServers.Count == 0) return;

        var mcpEnd = time.GetUtcNow() + McpWait;
        var wanted = mcpServers.ToHashSet(StringComparer.Ordinal);
        IReadOnlySet<string> present = new HashSet<string>();

        await Poll(async (c, t) => present = await c.GetMcpServersWithToolsAsync(t),
            listed => wanted.All(listed.Contains),
            _ => null,
            mcpEnd,
            () => new AppEngineLaunchException(
                "antigravity_app_engine_mcp_timeout",
                "The Antigravity engine did not list every MCP server in time",
                $"App version: {appVersion}; expected: {string.Join(", ", wanted.Order())}; present: {string.Join(", ", present.Order())}"
            )
        );
    }

    static void ThrowIfExited(ILanguageServerProcess proc, string appVersion) {
        if (!proc.HasExited) return;

        throw new AppEngineLaunchException(
            "antigravity_app_engine_exited",
            "The Antigravity app's engine exited before it was ready",
            $"App version: {appVersion}; exit code: {proc.ExitCode?.ToString() ?? "unknown"}{Environment.NewLine}{proc.LogTail(LogTailBytes)}"
        );
    }

    static AppEngineLaunchException Rpc(LanguageServerRpcException ex, ILanguageServerProcess proc, string appVersion) => new(
        Unsupported,
        "The Antigravity app's engine does not support this version of the daemon's calls",
        $"App version: {appVersion}; method={ex.Method}; status={ex.Status}; body={ex.Body}{Environment.NewLine}{proc.LogTail(LogTailBytes)}"
    );
}
