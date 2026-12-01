using Capacitor.Cli.Core.GroupChats;

namespace Capacitor.Cli.Daemon.Acp;

/// <summary>The posture an interactive ACP launch started at, and what its launch did for it: whether the vendor asks
/// before every write and command, whether it loaded no MCP server but those in <c>session/new</c>, and whether the
/// vendor enforces read-only at all.</summary>
internal sealed record AcpLaunchPosture(string Posture, bool AsksForWrites, bool ExcludesAmbientMcp, bool Enforces) {
    /// <summary>A write launch whose enforcement nobody stated, taken as enforcing so nothing goes read-only live.</summary>
    public static readonly AcpLaunchPosture Unknown = new(AgentPostures.Write, false, false, Enforces: true);

    public static AcpLaunchPosture For(AcpVendorDescriptor descriptor, string posture) {
        var readOnly = posture == AgentPostures.ReadOnly;

        return new(posture,
            AsksForWrites: descriptor.ReadOnlyLaunchMode is { } mode && (readOnly || mode.Count == 0),
            ExcludesAmbientMcp: readOnly && descriptor.ExcludesAmbientMcp,
            Enforces: descriptor.EnforcesReadOnlyAsks);
    }
}
