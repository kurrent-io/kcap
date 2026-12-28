namespace Capacitor.Models.Transcripts.Harness.Kiro;

/// What a Kiro tool call did, in the vendor-neutral vocabulary. Kiro's native tools carry their kind in
/// their name, older and current names alike, since stored sessions hold both; an MCP tool, `use_aws` and the
/// rest are `other`.
public static class KiroToolKinds {
    public static string Of(string toolName) => toolName switch {
        "fs_read" or "read" or "read_file" => AcpToolKind.Read,
        "fs_write"                         => AcpToolKind.Edit,
        "execute_bash" or "shell"          => AcpToolKind.Execute,
        "glob" or "grep"                   => AcpToolKind.Search,
        "web_search" or "web_fetch"        => AcpToolKind.Fetch,
        "thinking"                         => AcpToolKind.Think,
        _                                  => AcpToolKind.Other,
    };
}
