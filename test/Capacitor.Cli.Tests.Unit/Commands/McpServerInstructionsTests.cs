using Capacitor.Cli.Commands;

namespace Capacitor.Cli.Tests.Unit.Commands;

public class McpServerInstructionsTests {
    /// <summary>Claude Code keeps the first 2,048 characters of a server's instructions and drops the rest.</summary>
    const int ClaudeCodeInstructionsCap = 2048;

    public static IEnumerable<Func<(string Server, string Instructions)>> AllInstructions() {
        yield return () => ("kcap-analytics", McpAnalyticsServer.ServerInstructions);
        yield return () => ("kcap-context", McpContextServer.Instructions);
        yield return () => ("kcap-pages", McpArtefactsServer.ServerInstructions);
        yield return () => ("kcap-handoff", McpHandoffServer.ServerInstructions);
        yield return () => ("kcap-knowledge", McpKnowledgeServer.ServerInstructions);
        yield return () => ("kcap-memory", McpMemoryServer.ServerInstructions);
        yield return () => ("kcap-pass", McpPassServer.ServerInstructions);
        yield return () => ("kcap-plans", McpPlansServer.ServerInstructions);
        yield return () => ("kcap-review-context", McpReviewContextServer.Instructions);
        yield return () => ("kcap-review", McpReviewServer.ServerInstructions);
        yield return () => ("kcap-sessions", McpSessionsServer.ServerInstructions);
        yield return () => ("kcap-workitems", McpWorkItemsServer.ServerInstructions);
        yield return () => ("kcap-pages out of scope", McpArtefactsServer.OutOfScopeInstructions);
        yield return () => ("kcap-plans out of scope", McpPlansServer.OutOfScopeInstructions);
        yield return () => ("kcap-workitems out of scope", McpWorkItemsServer.OutOfScopeInstructions);
    }

    [Test]
    [MethodDataSource(nameof(AllInstructions))]
    public async Task Instructions_fit_in_what_Claude_Code_keeps(string server, string instructions) =>
        await Assert.That(instructions.Length).IsLessThanOrEqualTo(ClaudeCodeInstructionsCap).Because(server);

    /// <summary>A hosted group agent pulls what it missed instead of being sent it and answers a question once, and the instructions are re-read
    /// on every request, so they stay short.</summary>
    [Test]
    public async Task The_context_instructions_teach_pulling_missed_turns_and_answering_once() {
        await Assert.That(McpContextServer.Instructions).Contains("not copied to you");
        await Assert.That(McpContextServer.Instructions).Contains("missed turns");
        await Assert.That(McpContextServer.Instructions).Contains("read_log");
        await Assert.That(McpContextServer.Instructions).Contains("only what you need");
        await Assert.That(McpContextServer.Instructions).Contains("post_reply");
        await Assert.That(McpContextServer.Instructions.Length).IsLessThanOrEqualTo(400);
    }
}
