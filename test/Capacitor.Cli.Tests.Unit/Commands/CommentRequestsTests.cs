using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;

namespace Capacitor.Cli.Tests.Unit.Commands;

public class CommentRequestsTests {
    static JsonObject Args(string json) => JsonNode.Parse(json)!.AsObject();

    /// <summary>The agent is named as the server records vendors, where its process name differs.</summary>
    [Test]
    [Arguments("claude", "claude")]
    [Arguments("codex", "codex")]
    [Arguments("cursor-agent", "cursor")]
    [Arguments("agy", "antigravity")]
    [Arguments(null, null)]
    public async Task The_agent_is_named_as_the_server_records_it(string? process, string? agent) =>
        await Assert.That(CommentRequests.AgentOf(process is null ? null : new CodingAgentAncestor(process, 42))).IsEqualTo(agent);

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

        var found = CommentRequests.AgentFor(stamp, Env, () => process is null ? null : new CodingAgentAncestor(process, 42));

        await Assert.That(found).IsEqualTo(agent);
    }

    /// <summary>A comment id cannot walk out of its route.</summary>
    [Test]
    [Arguments("..")]
    [Arguments(".")]
    [Arguments("a/b")]
    [Arguments(@"a\b")]
    public async Task A_comment_id_that_leaves_its_route_is_refused(string id) =>
        await Assert.That(() => CommentRequests.CommentUrl("https://kcap.test", new JsonObject { ["comment_id"] = id }))
            .Throws<ArgumentException>();

    [Test]
    public async Task An_object_key_reaches_its_comments_as_one_segment() =>
        await Assert.That(CommentRequests.CommentsUrl("https://kcap.test", Args("""{"object_key":"page:a1/b"}""")))
            .IsEqualTo("https://kcap.test/api/comments/page%3Aa1%2Fb");

    /// <summary>The post carries the agent, and the quote and anchor only when given; an anchor below 1 is refused.</summary>
    [Test]
    public async Task A_post_carries_its_agent_and_only_the_fields_given() {
        var bare = CommentRequests.PostBody(Args("""{"text":"Typo"}"""), "codex");
        var full = CommentRequests.PostBody(Args("""{"text":"Typo","quote":"the intro","anchor":3}"""), "claude");

        await Assert.That(bare.ToJsonString()).IsEqualTo("""{"text":"Typo","agent":"codex"}""");
        await Assert.That(full.ToJsonString()).IsEqualTo("""{"text":"Typo","agent":"claude","quote":"the intro","anchor":3}""");
        await Assert.That(() => CommentRequests.PostBody(Args("""{"text":"Typo","anchor":0}"""), "claude")).Throws<ArgumentException>();
    }
}
