namespace Capacitor.Cli.Core.ContextLog;

/// <summary>Per-vendor capability tokens a daemon reports in <see cref="DaemonConnect.HostedVendorCapabilities"/>.</summary>
public static class HostedVendorCapabilities {
    /// <summary>Native history injection at launch and between turns (Codex app-server).</summary>
    public const string SeedInject = "seed-inject/1";

    /// <summary>A synthesized native session, at launch only (Claude).</summary>
    public const string SeedFile = "seed-file/1";

    /// <summary>The vendor takes the kcap-context server through its own channel.</summary>
    public const string ReservedServer = "reserved-mcp/1";

    /// <summary>The runtime attests each turn end.</summary>
    public const string TurnAttest = "turn-attest/1";

    /// <summary>A read-only launch is enforced, not only instructed.</summary>
    public const string AskReadOnly = "ask-read-only/1";

    /// <summary>A running agent's posture changes without a relaunch.</summary>
    public const string PostureLive = "posture-live/1";
}
