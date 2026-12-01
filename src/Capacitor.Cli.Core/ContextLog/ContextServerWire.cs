using System.Security.Cryptography;

namespace Capacitor.Cli.Core.ContextLog;

/// <summary>The names and environment the reserved <c>kcap-context</c> MCP server is launched with.</summary>
public static class ContextServerWire {
    /// <summary>Every launch names its server <see cref="ServerIdPrefix"/> plus a fresh nonce.</summary>
    public const string ServerIdPrefix = "kcap-context-";

    public const string Command    = "mcp";
    public const string Subcommand = "context";

    /// <summary>Path of a one-shot 0600 file holding the bridge URL; the server reads it once, then deletes it.</summary>
    public const string BridgeFileEnvVar = "KCAP_CONTEXT_BRIDGE_FILE";

    /// <summary>Comma-separated tool names the launch exposes.</summary>
    public const string ToolsEnvVar = "KCAP_CONTEXT_TOOLS";

    /// <summary>Bridge path of a log read; the body is a <see cref="ContextLogReadRequest"/> without the agent id.</summary>
    public const string ReadLogLeaf = "/context/read-log";

    public const string ReadLog = "read_log";

    /// <summary>Bridge path of a reply; the body is a <see cref="GroupChats.GroupChatReplyRequest"/> without the agent id.</summary>
    public const string PostReplyLeaf = "/context/post-reply";

    public const string PostReply = "post_reply";

    /// <summary>The server id for a nonce; approval matches this exact id only.</summary>
    public static string ServerIdFor(string nonce) => ServerIdPrefix + nonce;

    /// <summary>32 lowercase hex characters from a CSPRNG.</summary>
    public static string NewNonce() => RandomNumberGenerator.GetHexString(32, lowercase: true);
}
