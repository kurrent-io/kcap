namespace Capacitor.Models.ToolViews;

/// What a row groups under. A read is a read whether a native tool, a shell command or an MCP server did it.
public enum ToolRowCategory { Read, Edit, Command, Search, WebSearch, Fetch, Skill, Agent, Plan, Question, Mcp, Other }
