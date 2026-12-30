using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.Kiro;

/// <summary>
/// Watches Kiro's MCP notifications and trips when the reviewer's surface is not exactly what this launch
/// injected. A tripwire for a source-suppression failure (Kiro ignoring <c>KIRO_HOME</c>, or a new global
/// config source), not the containment itself.
/// <para>Each notification is judged on arrival: there is no initialization-complete event, and a
/// sampled check can miss a server that starts and is used between samples.</para>
/// <para>Membership, not counting. Injected names carry a per-launch GUID, so a suppression failure
/// shows up as the operator's own server names, and kiro-cli announces an injected server more than once,
/// so a count rule would reap every reviewer.</para>
/// <para>Not detected: a build that stops announcing extra servers. Accepted, since the boundary is the
/// suppression.</para>
/// </summary>
internal sealed class KiroMcpSurfaceMonitor {
    internal const string InitializedMethod = "_kiro.dev/mcp/server_initialized";
    internal const string InitFailureMethod = "_kiro.dev/mcp/server_init_failure";

    /// <summary>Kiro Crew's engine lists the session's servers and their states here, at each change.</summary>
    internal const string EngineStatusMethod = "_kiro/mcp/status";

    readonly IReadOnlySet<string> _injected;
    readonly string _resultChannelWireName;
    readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    readonly Lock _gate = new();
    readonly TaskCompletionSource _resultChannelSettled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    string? _violation;

    internal KiroMcpSurfaceMonitor(IReadOnlySet<string> injectedWireNames, string resultChannelWireName) {
        _injected = injectedWireNames;
        _resultChannelWireName = resultChannelWireName;
    }

    /// <summary>The coded failure, or null while the surface is still exactly the injected set.
    /// Sticky: the first violation is the one reported, because a later one may be a consequence.</summary>
    internal string? Violation { get { lock (_gate) return _violation; } }

    /// <summary>
    /// Whether the result channel has actually started. A readiness check, NOT the containment check
    /// — requiring it catches only TOTAL silence, never the selective omission described above.
    /// </summary>
    internal bool ResultChannelReady {
        get { lock (_gate) return _seen.Contains(_resultChannelWireName); }
    }

    static readonly TimeSpan ResultChannelBound = TimeSpan.FromSeconds(60);

    /// <summary>For Kiro Crew's engine, which opens a session and runs its turns while servers are still connecting:
    /// a turn started before the result channel has no way to report, and ends as if it had.</summary>
    internal async Task WaitForResultChannelAsync(TimeProvider time, CancellationToken ct) {
        try {
            await _resultChannelSettled.Task.WaitAsync(ResultChannelBound, time, ct).ConfigureAwait(false);
        } catch (TimeoutException) {
            throw new InvalidOperationException(
                "kiro_reviewer_result_channel_unavailable: the injected result channel did not start within "
              + $"{ResultChannelBound.TotalSeconds:0}s, so the reviewer has no way to deliver a result.");
        }

        if (Violation is { } violation) throw new InvalidOperationException(violation);
    }

    /// <summary>Judged on arrival, on the connection's own read loop.</summary>
    internal void Observe(AcpNotification notification) {
        Judge(notification);
        if (Violation is not null || ResultChannelReady) _resultChannelSettled.TrySetResult();
    }

    void Judge(AcpNotification notification) {
        if (notification.Params is not { } payload) return;

        switch (notification.Method) {
            case InitializedMethod or InitFailureMethod when payload.Str("serverName") is { Length: > 0 } serverName:
                Judge(serverName, started: notification.Method == InitializedMethod, failed: notification.Method == InitFailureMethod);
                break;

            case EngineStatusMethod when payload.Arr("servers") is { } servers:
                foreach (var server in servers.EnumerateArray()) {
                    if (server.Str("name") is { Length: > 0 } name)
                        Judge(name, started: server.Str("status") == "connected", failed: server.Str("status") == "failed",
                            server.Str("errorMessage"));
                }
                break;
        }
    }

    void Judge(string serverName, bool started, bool failed, string? error = null) {
        lock (_gate) {
            if (_violation is not null) return;   // sticky

            if (failed) {
                // Only the result channel's failure is fatal: without it the reviewer cannot report at
                // all, and the round would otherwise die as a silent timeout with no diagnosis.
                if (string.Equals(serverName, _resultChannelWireName, StringComparison.Ordinal))
                    _violation =
                        "kiro_reviewer_result_channel_unavailable: the injected result channel failed to "
                      + $"start{(error is null ? "" : $" ({AcpHostedAgentRuntime.SanitizeForForward(error)})")}, "
                      + "so the reviewer has no way to deliver a result. Failing the round now "
                      + "rather than letting it time out with no diagnosis.";
                return;
            }

            if (!_injected.Contains(serverName)) {
                _violation =
                    $"kiro_reviewer_mcp_surface_unexpected: MCP server '{serverName}' initialized but is "
                  + "not one this launch injected. The reviewer's callable surface must be exactly the "
                  + "injected set, so the isolated KIRO_HOME is no longer suppressing the operator's "
                  + "global servers.";
                return;
            }

            // Recorded for readiness, never counted: kiro-cli (2.16.0) announces one injected server's
            // initialization more than once, and an injected name is a per-launch GUID nothing else can
            // stand up under — see the class doc.
            if (started) _seen.Add(serverName);
        }
    }

    /// <summary>The wire names a launch's injected specs carry — the monitor's expected set.</summary>
    internal static IReadOnlySet<string> InjectedNames(IReadOnlyList<AcpMcpServerSpec> injected) =>
        injected.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>Builds a monitor for a review launch, or null when this vendor/launch is not one.</summary>
    internal static KiroMcpSurfaceMonitor? For(
            AcpVendorDescriptor descriptor, bool isReviewFlow,
            IReadOnlyList<AcpMcpServerSpec>? injected, LaunchIdentity? identity) =>
        isReviewFlow
     && descriptor.Vendor == AcpVendorDescriptors.Kiro.Vendor
     && injected is { Count: > 0 }
     && identity is not null
            ? new KiroMcpSurfaceMonitor(InjectedNames(injected), identity.ResultChannelWireName)
            : null;
}
