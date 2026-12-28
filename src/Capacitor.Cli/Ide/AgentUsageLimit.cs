namespace Capacitor.Cli.Ide;

/// <param name="Kind"><c>blocked</c>, <c>retrying</c> or <c>failed</c>, or a kind the daemon added since.</param>
/// <param name="Options">Empty unless the vendor is asking a question.</param>
internal sealed record AgentUsageLimit(string Kind, string Summary, string Prompt, AgentUsageLimitOption[] Options);
