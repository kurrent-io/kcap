namespace Capacitor.Models.Transcripts.Tools;

/// The words a tool call's and a result's open string fields take. The schema leaves the fields open, so a reader shows
/// a word that is not here as it was recorded, and never as success.
public static class ToolTerms {
    public const string CallToolResult = "call_tool_result";

    public static class Via {
        public const string Native = "native";
        public const string Shell  = "shell";
        public const string Code   = "code";
        public const string Mcp    = "mcp";
        public const string Other  = "other";
    }

    public static class Actor {
        public const string Agent = "agent";
        public const string User  = "user";
    }

    public static class Input {
        public const string Command = "command";
        public const string Code    = "code";
        public const string Patch   = "patch";
        public const string Before  = "before";
        public const string After   = "after";
        public const string Content = "content";
        public const string Prompt  = "prompt";
    }

    public static class Change {
        public const string Write  = "write";
        public const string Create = "create";
        public const string Edit   = "edit";
        public const string Delete = "delete";
        public const string Move   = "move";
    }

    public static class AgentAction {
        public const string Spawn   = "spawn";
        public const string Message = "message";
        public const string List    = "list";
        public const string Wait    = "wait";
        public const string Resume  = "resume";
        public const string Close   = "close";
    }

    public static class Plan {
        public const string Replace = "replace";
        public const string Create  = "create";
        public const string Update  = "update";
    }

    public static class Outcome {
        public const string Succeeded = "succeeded";
        public const string Failed    = "failed";
        public const string Denied    = "denied";
        public const string Cancelled = "cancelled";
        public const string Unknown   = "unknown";
    }

    public static class Origin {
        public const string Reported  = "reported";
        public const string Synthetic = "synthetic";
    }

    public static class Provenance {
        public const string HarnessReported = "harness_reported";
        public const string NameParsed      = "name_parsed";
    }

    public static class McpMethod {
        public const string CallTool      = "tools/call";
        public const string ReadResource  = "resources/read";
        public const string ListResources = "resources/list";
        public const string GetPrompt     = "prompts/get";
        public const string ListPrompts   = "prompts/list";
    }

    public static class McpError {
        public const string Tool      = "tool";
        public const string Protocol  = "protocol";
        public const string Transport = "transport";
    }
}
