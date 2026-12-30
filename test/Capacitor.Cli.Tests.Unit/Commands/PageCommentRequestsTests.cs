using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;

namespace Capacitor.Cli.Tests.Unit.Commands;

public class PageCommentRequestsTests {
    static JsonObject Args(string json) => JsonNode.Parse(json)!.AsObject();

    /// <summary>The agent is named as the server records vendors, where its process name differs.</summary>
    [Test]
    [Arguments("claude", "claude")]
    [Arguments("codex", "codex")]
    [Arguments("cursor-agent", "cursor")]
    [Arguments("agy", "antigravity")]
    [Arguments(null, null)]
    public async Task The_agent_is_named_as_the_server_records_it(string? process, string? agent) =>
        await Assert.That(PageCommentRequests.AgentOf(process is null ? null : new CodingAgentAncestor(process, 42))).IsEqualTo(agent);

    /// <summary>The agent comes from the registration's stamp, the environment Claude Code and Codex export, or the agent
    /// process above, in that order; an IDE-started server has only the stamp. A stamp kcap never writes is ignored.</summary>
    [Test]
    [Arguments("cursor", null, null, "cursor")]
    [Arguments(null, "s1", null, "claude")]
    [Arguments(null, null, "agy", "antigravity")]
    [Arguments("bogus", null, "codex", "codex")]
    [Arguments("bogus", null, null, null)]
    [Arguments(null, null, null, null)]
    public async Task The_comment_agent_comes_from_the_stamp_the_environment_or_the_process_above(
            string? stamp, string? claudeSession, string? process, string? agent) {
        string? Env(string name) => name == "CLAUDE_CODE_SESSION_ID" ? claudeSession : null;

        var found = PageCommentRequests.AgentFor(stamp, Env, () => process is null ? null : new CodingAgentAncestor(process, 42));

        await Assert.That(found).IsEqualTo(agent);
    }

    /// <summary>A comment id cannot walk out of its route.</summary>
    [Test]
    [Arguments("..")]
    [Arguments(".")]
    [Arguments("a/b")]
    [Arguments(@"a\b")]
    public async Task A_comment_id_that_leaves_its_route_is_refused(string id) =>
        await Assert.That(() => PageCommentRequests.CommentUrl("https://kcap.test", new JsonObject { ["comment_id"] = id }))
            .Throws<ArgumentException>();

    [Test]
    public async Task A_page_named_by_its_link_reaches_its_comments() =>
        await Assert.That(PageCommentRequests.CommentsUrl("https://kcap.test", Args("""{"page_id":"https://kcap.test/pages/a1"}""")))
            .IsEqualTo("https://kcap.test/api/artefacts/a1/comments");

    /// <summary>The post carries the agent, and the quote and version only when given; a version below 1 is refused.</summary>
    [Test]
    public async Task A_post_carries_its_agent_and_only_the_fields_given() {
        var bare = PageCommentRequests.PostBody(Args("""{"text":"Typo"}"""), "codex");
        var full = PageCommentRequests.PostBody(Args("""{"text":"Typo","quote":"the intro","version":3}"""), "claude");

        await Assert.That(bare.ToJsonString()).IsEqualTo("""{"text":"Typo","agent":"codex"}""");
        await Assert.That(full.ToJsonString()).IsEqualTo("""{"text":"Typo","agent":"claude","quote":"the intro","version":3}""");
        await Assert.That(() => PageCommentRequests.PostBody(Args("""{"text":"Typo","version":0}"""), "claude")).Throws<ArgumentException>();
    }
}
