namespace Capacitor.Cli.Core.ContextLog;

/// <summary>The MCP definition of each tool on the <c>kcap-context</c> server.</summary>
public static class ContextServerToolSchemas {
    public const string ReadLogDescription =
        "Read the group conversation you share with other agents; its history is not copied to you. When a message says you " +
        "missed turns, read from the position it gives before acting, and only what you need. Pass the returned cursor as " +
        "`from` to continue a truncated read. A cut message is read whole with an `item:` cursor, a page at a time: follow " +
        "`next_from` while it appears and join the pages. Each line of a message after its first is indented two spaces; " +
        "remove that indent for the text as written.";

    public const string ReadLogInput =
        """
        {"type":"object","properties":{
          "from":{"type":"string","description":"Log cursor to read after; omit for the start of what you may read."},
          "to":{"type":"string","description":"Log cursor to read through; omit for the end of what you may read."},
          "filter":{"type":"object","properties":{
            "authors":{"type":"array","items":{"type":"string"}},
            "kinds":{"type":"array","items":{"type":"string","enum":["user_message","agent_message","tool_interaction","compaction_summary","note"]}},
            "text":{"type":"string"}}}}}
        """;

    public const string PostReplyDescription =
        "Answer a question you were asked, once, with the turn_id the request named; put your whole answer in `text`.";

    public const string PostReplyInput =
        """
        {"type":"object","required":["turn_id","text"],"properties":{
          "turn_id":{"type":"string","format":"uuid","description":"The turn id your request named."},
          "text":{"type":"string","maxLength":65536,"description":"Your whole answer to that one question."}}}
        """;
}
