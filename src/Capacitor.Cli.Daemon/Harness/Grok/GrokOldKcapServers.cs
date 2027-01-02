using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Core.Harness.Grok;
using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Daemon.Harness.Grok;

/// <summary>The servers an older kcap registered, under names kcap registers no more, in the configs Grok starts servers from:
/// its own, and Cursor's, which it imports.</summary>
static class GrokOldKcapServers {
    internal static IReadOnlyList<KcapMcpServer> Find(GrokPaths grok, CursorPaths cursor) => [
        .. GrokConfigToml.ReadKcapServers(grok).Concat(Cursors(cursor.UserMcpJson))
            .Where(s => s.OldToolset is not null && KcapMcpReplacements.ByOldName.ContainsKey(s.Name))
            .Select(s => KcapMcpReplacements.OldRegistration(s.Name)!).DistinctBy(s => s.Name)];

    static IReadOnlyList<ConfiguredKcapServer> Cursors(string path) {
        try { return McpRegistrationAudit.ReadKcapServers(File.ReadAllTextShared(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }
}
