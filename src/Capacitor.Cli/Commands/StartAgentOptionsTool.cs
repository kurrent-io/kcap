using System.Text;
using System.Text.Json;

namespace Capacitor.Cli.Commands;

/// <summary>The <c>list_start_agent_options</c> tool: which of the caller's daemons run on this machine,
/// with room and harnesses, read before a <c>start_agent</c> call so the agent can stop early or ask
/// the user which harness to start.</summary>
static class StartAgentOptionsTool {
    internal const string Name  = "list_start_agent_options";
    internal const string Route = "/api/daemons";

    internal const string StartADaemon = "The user starts one with `kcap daemon start -d`, then calls this again.";

    internal const string NoMachineId =
        "No daemon can start an agent here: no kcap daemon has ever run on this machine, so a start on this machine would be refused. " + StartADaemon;

    internal const string UnreadableAnswer =
        "Error: the daemon list (GET /api/daemons) could not be read. Nothing was started; retry the call.";

    internal const string HostedCaller =
        "this session is itself a hosted agent: start_agent runs a start on the daemon hosting it, so there is no daemon to choose and daemon is ignored.";

    internal const string ElsewhereHeading =
        "daemons on other machines, ONLY for a start the user explicitly asked to run on another machine (pass the name as remote_daemon, and cwd as one of its repositories exactly as listed):";

    /// <summary>A wildcard allowlist advertises up to 500 repositories per prefix; a refused start lists them all.</summary>
    internal const int MaxListedRepositories = 30;

    internal const string HostingDaemonUnlisted =
        "The daemon hosting this agent is not among the daemons this machine can identify, so its harnesses are unknown here. Ask the user which harness to start, and pass it as vendor; a harness that daemon lacks is refused with the ones it has.";

    internal const string AskForHarness =
        "If the user did not name the harness to start, ask them which one of the listed harnesses to use before calling start_agent, and pass it as vendor.";

    internal static McpTool Describe() => new(
        Name,
        "Before start_agent: list which of the user's daemons are connected on THIS machine, how many agent slots each has free, and which harnesses (vendors) each can start, plus the harness running this session. " +
        "start_agent launches on a daemon on this machine, so call this first: when it says no daemon runs here, stop and tell the user how to start one instead of calling start_agent, unless the user asked for another machine. " +
        "It also lists the user's daemons on other machines with their repositories; use one only when the user explicitly asked to start the agent on another machine. " +
        "When the user did not name a harness, ask them to pick one of the listed harnesses. " +
        "Read-only and side-effect-free: this does NOT start anything.",
        new("object", new(), []),
        McpToolAnnotations.Read
    );

    internal static (string Text, bool IsError) Render(
            int status, string body, string? localMachineId, string? driverVendor, string? callerAgentId = null) {
        if (status is < 200 or >= 300) return ($"Error: HTTP {status} — {body}", true);

        using var document = TryParse(body);
        if (document is null || !document.RootElement.IsArray) return (UnreadableAnswer, true);

        var driver = driverVendor is { Length: > 0 } ? driverVendor : "unknown";
        var text   = new StringBuilder($"harness running this session: {driver}\n");
        var hosted = callerAgentId is { Length: > 0 };

        if (hosted) text.Append(HostedCaller).Append('\n');

        var connected = document.RootElement.EnumerateArray()
            .Where(d => d.IsObject && d.Bool("connected") != false && d.Str("name") is { Length: > 0 })
            .ToList();

        var here      = connected.Where(d => localMachineId is not null && d.Str("machine_id") == localMachineId).ToList();
        var elsewhere = connected.Where(d => localMachineId is null || d.Str("machine_id") != localMachineId).ToList();

        if (localMachineId is null)
            text.Append(hosted ? HostingDaemonUnlisted : NoMachineId);
        else if (here.Count == 0 && hosted)
            text.Append(HostingDaemonUnlisted);
        else if (here.Count == 0)
            text.Append("No daemon of yours is connected on this machine, so a start on this machine would be refused. ").Append(StartADaemon);
        else {
            text.Append("daemons on this machine:\n");

            foreach (var daemon in here) text.Append(DescribeDaemon(daemon)).Append('\n');

            if (here.Count > 1)
                text.Append(hosted
                    ? "The daemon hosting this agent is one of these; a harness it lacks is refused with the ones it has.\n"
                    : "Several daemons run here: ask the user which one, and pass it as daemon.\n");

            text.Append(AskForHarness);
        }

        if (elsewhere.Count > 0) {
            text.Append("\n\n").Append(ElsewhereHeading);

            foreach (var daemon in elsewhere) text.Append('\n').Append(DescribeRemoteDaemon(daemon));
        }

        return (text.ToString(), false);
    }

    static string DescribeRemoteDaemon(JsonElement daemon) {
        var line = new StringBuilder(DescribeDaemon(daemon));

        if (daemon.Str("machine_id") is not { Length: > 0 })
            line.Append(" (its machine is not reported: the daemon is too old)");

        var repositories = daemon.Arr("repo_paths") is { } paths
            ? paths.EnumerateArray().Where(e => e.IsString).Select(e => e.GetString()).OfType<string>().ToList()
            : [];

        if (repositories.Count == 0) return line.Append("\n  repositories: none reported, so a start there is refused").ToString();

        line.Append("\n  repositories:");
        foreach (var path in repositories.Take(MaxListedRepositories)) line.Append("\n  - ").Append(path);

        if (repositories.Count > MaxListedRepositories)
            line.Append($"\n  ({repositories.Count - MaxListedRepositories} more; a start in an unlisted path is refused with the full list)");

        return line.ToString();
    }

    static string DescribeDaemon(JsonElement daemon) {
        var platform = daemon.Str("platform") is { Length: > 0 } os ? $" ({os})" : "";
        var line     = new StringBuilder($"- {daemon.Str("name")}{platform}: ");

        var active = daemon.Num("active_agents");

        line.Append((daemon.Num("max_agents"), active) switch {
            (null, _) or (_, null) => "agent slots not reported",
            // A daemon configured with 0 runs any number of agents.
            (0, var a)             => $"{a} agents running, no limit",
            (var m, var a)         => a >= m ? $"at capacity ({a} of {m} agent slots in use)" : $"{a} of {m} agent slots in use"
        });

        line.Append("; harnesses: ").Append(daemon.Arr("supported_vendors") is { } vendors
            ? Names(vendors) is { Length: > 0 } names ? names : "none"
            : "not reported (the daemon is too old; updating kcap and restarting it fixes that)");

        return line.ToString();
    }

    static string Names(JsonElement array) =>
        string.Join(", ", array.EnumerateArray().Where(e => e.IsString).Select(e => e.GetString()).OfType<string>());

    static JsonDocument? TryParse(string body) {
        try {
            return JsonDocument.Parse(body);
        } catch (JsonException) {
            return null;
        }
    }
}
