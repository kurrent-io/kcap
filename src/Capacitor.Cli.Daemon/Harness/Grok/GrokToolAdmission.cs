using System.Text.Json;
using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Daemon.Acp;

namespace Capacitor.Cli.Daemon.Harness.Grok;

/// <summary>
/// Grok names an MCP call structurally: a <c>use_tool</c> call whose <c>rawInput</c> is
/// <c>{variant: "UseTool", tool_name: "&lt;server&gt;__&lt;tool&gt;"}</c>, with the same name as its title.
/// Only the unattended-safe tools of the servers this launch injects are admitted, by that whole name; every
/// other frame, an edit or a command included, is not.
/// </summary>
internal static class GrokToolAdmission {
    internal static readonly UnattendedToolAdmitter Admitter = new(AdmittedFor, IsAdmitted);

    internal static IReadOnlySet<string> AdmittedFor(IReadOnlyList<AcpMcpServerSpec> injected, LaunchIdentity identity) =>
        injected.SelectMany(server => (InjectedReviewTools.Find(server, identity)
                ?? throw new InvalidOperationException(
                    $"grok_reviewer_unclassified_server: '{server.Name}' has no unattended-safe tool classification."))
            .Select(tool => $"{server.Name}__{tool}")).ToHashSet(StringComparer.Ordinal);

    internal static bool IsAdmitted(JsonElement toolCall, IReadOnlySet<string> admitted) {
        if (admitted.Count == 0 || toolCall.ValueKind != JsonValueKind.Object) return false;
        if (toolCall.Obj("_meta")?.Obj("x.ai/tool")?.Str("name") != "use_tool") return false;
        if (toolCall.Obj("rawInput") is not { } raw || raw.Str("variant") != "UseTool" || raw.Str("tool_name") is not { } name) return false;

        return toolCall.Str("title") == name && admitted.Contains(name);
    }
}
