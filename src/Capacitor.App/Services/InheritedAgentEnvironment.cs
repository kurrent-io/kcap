using System.Collections;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;

namespace Capacitor.App.Services;

/// <summary>
/// The kcap variables a desktop app launched from inside an agent session inherits from that
/// session's shell (<c>open -a</c> passes the caller's environment through). None of them describe
/// the app: the session ids and hosted-agent markers name the agent, and under a hosted agent the
/// server, profile and daemon overrides are the ones its daemon stamped. Left in place, the URL
/// override hides the profile name, so the onboarding wizard reruns and rewrites the daemon name.
/// </summary>
public static class InheritedAgentEnvironment {
    static readonly string[] SessionVars = [
        "KCAP_SESSION_ID", "CLAUDE_CODE_SESSION_ID", "CODEX_THREAD_ID",
        HostedAgent.AgentIdVar, HostedAgent.RenderedVar, HostedAgent.BridgeUrlVar, HostedAgent.SessionKindVar,
        HostedAgent.FlowRoleVar, HostedAgent.DaemonEpochVar, HostedAgent.DaemonIdVar, HostedAgent.HostedAppServerVar,
        HostedAgent.CodexAutoReviewVar, HostedAgent.SkipVar, HostedAgent.DaemonAgentIdVar, HostedAgent.PrivateSpawnVar,
    ];

    static readonly string[] HostedMarkers = [
        HostedAgent.AgentIdVar, HostedAgent.SessionKindVar, HostedAgent.DaemonIdVar, HostedAgent.DaemonAgentIdVar,
        HostedAgent.PrivateSpawnVar,
    ];

    /// <summary>Overrides a user may export on purpose, so dropped only when a hosted-agent marker shows a daemon set them.</summary>
    static readonly string[] HostedOverrides = [ProfileOverrides.UrlVar, ProfileOverrides.ProfileVar, DaemonNameResolver.NameVar];

    /// <summary>The names in <paramref name="env"/> to drop, in a stable order.</summary>
    public static IReadOnlyList<string> ToRemove(IReadOnlyDictionary<string, string?> env) {
        bool Set(string name) => env.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value);

        var names = SessionVars.Where(env.ContainsKey).ToList();
        if (HostedMarkers.Any(Set)) names.AddRange(HostedOverrides.Where(env.ContainsKey));
        return names;
    }

    /// <summary>Drops them from this process before anything reads them; returns what was dropped.</summary>
    public static IReadOnlyList<string> RemoveFromProcess() {
        var env = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            env[(string)entry.Key] = entry.Value as string;

        var names = ToRemove(env);
        foreach (var name in names) Environment.SetEnvironmentVariable(name, null);
        return names;
    }
}
