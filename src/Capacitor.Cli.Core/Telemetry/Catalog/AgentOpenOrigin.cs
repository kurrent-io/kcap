namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>Where a session the desktop app opens runs: on this machine's daemon, another machine's, or only on the server.</summary>
public enum AgentOpenOrigin { ThisMachine, OtherMachine, Server }

public static class AgentOpenOrigins {
    public static string Wire(this AgentOpenOrigin origin) => origin switch {
        AgentOpenOrigin.ThisMachine  => "this_machine",
        AgentOpenOrigin.OtherMachine => "other_machine",
        _                            => "server",
    };
}
