using Google.Protobuf.WellKnownTypes;

namespace Capacitor.Models.Transcripts.Harness.Copilot;

/// The `copilot` extension slug, shaped as the server's records serialize: every field of a block present, null when
/// Copilot gave none. The server's read side unpacks these blocks into those records.
public static class CopilotExtension {
    public const string Slug = "copilot";

    /// On SessionStarted: the transcript's own context, or only <paramref name="source"/> on a fork's link.
    public static Struct Session(
            string? cwd            = null,
            string? gitRoot        = null,
            string? branch         = null,
            string? repository     = null,
            string? repositoryHost = null,
            string? hostType       = null,
            string? copilotVersion = null,
            string? producer       = null,
            string? source         = null
        ) {
        return new Struct {
            Fields = {
                ["cwd"]             = Text(cwd),
                ["git_root"]        = Text(gitRoot),
                ["branch"]          = Text(branch),
                ["repository"]      = Text(repository),
                ["repository_host"] = Text(repositoryHost),
                ["host_type"]       = Text(hostType),
                ["copilot_version"] = Text(copilotVersion),
                ["producer"]        = Text(producer),
                ["source"]          = Text(source),
            },
        };
    }

    /// On a subagent's prompt, reply, thinking or tool call: Copilot inlines a subagent's lines in its parent's
    /// transcript, tagged with this id.
    public static Struct Turn(string agentId) {
        return new Struct { Fields = { ["agent_id"] = Value.ForString(agentId) } };
    }

    /// On a tool result: the outcome flag, the human-facing detail when it differs from the result, and the
    /// subagent that ran the tool.
    public static Struct ToolResult(bool? success, string? detailedContent, string? agentId) {
        return new Struct {
            Fields = {
                ["success"]          = success is { } s ? Value.ForBool(s) : Value.ForNull(),
                ["detailed_content"] = Text(detailedContent),
                ["agent_id"]         = Text(agentId),
            },
        };
    }

    static Value Text(string? text) => text is null ? Value.ForNull() : Value.ForString(text);
}
