using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Core.ContextLog;

namespace Capacitor.Cli.Daemon.Services.ContextLog;

/// <summary>One launch's reserved context server. <see cref="ServerId"/> is fresh per launch and relaunch, and approval
/// matches exactly it; <see cref="BridgeFile"/> is the one-shot file holding the bridge URL, and every channel carries
/// only that path; <see cref="ConfigPath"/> is where a harness that reads a config file gets one, outside the worktree,
/// named for the server so a relaunch under the same agent id never shares it.</summary>
internal sealed record ContextServerLaunch(string ServerId, string BridgeFile, string[] Tools, string ConfigPath) {
    public static ContextServerLaunch For(string stateDirectory, string bridgeFile, string[] tools) {
        var serverId = ContextServerWire.ServerIdFor(ContextServerWire.NewNonce());

        return new(serverId, bridgeFile, tools, ContextServerConfigFiles.PathFor(stateDirectory, serverId));
    }

    public static readonly string[] Args = [ContextServerWire.Command, ContextServerWire.Subcommand];

    /// <summary>What <c>kcap mcp context</c> reads from its environment.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Environment => [
        new(ContextServerWire.BridgeFileEnvVar, BridgeFile),
        new(ContextServerWire.ToolsEnvVar, string.Join(',', Tools)),
    ];

    /// <summary>The <c>mcp__server__tool</c> names a Claude launch pre-approves.</summary>
    public IEnumerable<string> ClaudeToolNames => Tools.Select(tool => $"mcp__{ServerId}__{tool}");

    public AcpMcpServerSpec AcpSpec(string capacitorPath) =>
        new(ServerId, capacitorPath, Args, [.. Environment.Select(e => new AcpMcpServerEnvVar(e.Key, e.Value))]);
}
