using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Client;
using Capacitor.Remote.Models;

namespace Capacitor.Cli.Ide;

internal static class AgentTakesMapping {
    /// <summary>The daemon capability that takes uploaded files with a message.</summary>
    const string AttachCapability = "input/2";

    public static AgentTakes From(AgentRow row, AttachStatus? daemon, IReadOnlyList<DaemonInfo> remoteDaemons) =>
        new(Shell(row), Uploads(row, daemon, remoteDaemons));

    /// <summary>Claude and Codex run one typed into their terminal. A tool kcap talks to another way reads it as text, as
    /// Codex does on its app-server, which the server does not say of a remote agent.</summary>
    public static AgentTake Shell(AgentRow row) =>
        row.IsAttached ? AgentTake.No("attached")
        : AgentControlHost.IsProtected(row) ? AgentTake.No("participant")
        : row is { Vendor: "codex", HasTerminal: null } ? AgentTake.No("not_reported")
        : row.Vendor is "claude" or "codex" && HostedHarnessCatalog.ShowsTerminal(row.HasTerminal, row.Vendor) ? AgentTake.Yes
        : AgentTake.No("coding_tool");

    static AgentTake Uploads(AgentRow row, AttachStatus? daemon, IReadOnlyList<DaemonInfo> remoteDaemons) {
        if (row.IsAttached) return AgentTake.No("attached");
        if (AgentControlHost.IsProtected(row)) return AgentTake.No("participant");

        if (row.Origin != AgentOrigin.Remote) {
            if (daemon is not { State: AttachState.Connected, Capabilities: { } capabilities }) return AgentTake.No("daemon_unreachable");
            if (!capabilities.Contains(AttachCapability)) return AgentTake.No("daemon_outdated");
            // Codex's files are kept outside the checkout, so it takes them wherever it works.
            return row.Vendor == "codex" || row.WorkLocation == WorkLocationText.Owned ? AgentTake.Yes : AgentTake.No("in_place");
        }

        // The daemon fetches the files as its owner, and the server lists only the viewer's own daemons.
        if (remoteDaemons.FirstOrDefault(d => d.Name == row.DaemonName && d.OwnerUserId == row.OwnerUserId) is not { } host)
            return AgentTake.No("not_yours");
        if (!host.Connected) return AgentTake.No("daemon_unreachable");

        return LaunchAttachments.IsCapable(host.Version) ? AgentTake.Yes : AgentTake.No("daemon_outdated");
    }
}
