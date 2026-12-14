using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Recording.Harness.Antigravity;

namespace Capacitor.Cli.Recording.Tests.Unit.Harness.Antigravity;

/// <summary>
/// The live links of Antigravity subagents: from the parent transcript's INVOKE_SUBAGENT steps, and from the parent
/// a conversation's own database names. Drives the testable cores directly; the wrappers only bind the HTTP post.
/// </summary>
public class AntigravitySubagentLinkScanTests {
    [Test]
    public async Task Scan_posts_each_invoke_child_once_and_dedupes() {
        var posted = new HashSet<string>(StringComparer.Ordinal);
        var sent   = new List<string>();
        var lines = new[] {
            """{"type":"PLANNER_RESPONSE","content":"thinking"}""",
            """{"type":"INVOKE_SUBAGENT","content":"Created the following subagents:\n{\"conversationId\":\"6111e615-3caa-4fe8-9d55-b85c43f2cf1f\"}"}""",
        };
        await AntigravitySubagentLinks.ExtractAndPostSubagentLinks(lines, posted, child => { sent.Add(child); return Task.FromResult(true); }, _ => { });
        await AntigravitySubagentLinks.ExtractAndPostSubagentLinks(lines, posted, child => { sent.Add(child); return Task.FromResult(true); }, _ => { }); // re-scan
        await Assert.That(sent).IsEquivalentTo(new List<string> { "6111e615-3caa-4fe8-9d55-b85c43f2cf1f" }); // once
    }

    [Test]
    public async Task Scan_failed_post_is_retried_next_scan() {
        var posted = new HashSet<string>(StringComparer.Ordinal);
        var attempts = 0;
        var lines = new[] { """{"type":"INVOKE_SUBAGENT","content":"{\"conversationId\":\"6111e615-3caa-4fe8-9d55-b85c43f2cf1f\"}"}""" };
        await AntigravitySubagentLinks.ExtractAndPostSubagentLinks(lines, posted, _ => { attempts++; return Task.FromResult(false); }, _ => { }); // fail
        await AntigravitySubagentLinks.ExtractAndPostSubagentLinks(lines, posted, _ => { attempts++; return Task.FromResult(true); }, _ => { });  // retry, succeed
        await Assert.That(attempts).IsEqualTo(2);
        await Assert.That(posted).Contains("6111e615-3caa-4fe8-9d55-b85c43f2cf1f");
    }

    const string Conversation = "23e2edc3-c77c-4e87-800c-1d087daf6379";
    const string Parent       = "b3890ea7-36d2-4bd3-b7cf-186efc4a971e";

    [TempDir] public required TempDir Tmp { get; init; }

    string Transcript => Tmp.PathTo(Path.Combine("antigravity", "brain", Conversation, ".system_generated", "logs", "transcript_full.jsonl"));

    /// <summary>A database not written yet, or a refused post, leaves the link for a later drain; once accepted it
    /// is not posted again.</summary>
    [Test]
    public async Task Link_to_the_starting_conversation_retries_until_it_is_accepted() {
        var state   = new WatchState();
        var reads   = new Queue<AntigravityLineage?>([null, new(Parent), new(Parent), new(Parent)]);
        var accepts = new Queue<bool>([false, true]);
        var posts   = new List<(string Parent, string Child)>();

        for (var i = 0; i < 4; i++) {
            await AntigravitySubagentLinks.LinkToStartingConversation(state, Conversation, Transcript, _ => reads.Dequeue(),
                (parent, child) => { posts.Add((parent, child)); return Task.FromResult(accepts.Dequeue()); });
        }

        await Assert.That(posts).IsEquivalentTo([(Parent, Conversation), (Parent, Conversation)]);
        await Assert.That(reads.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_top_level_conversation_posts_no_link_and_reads_its_database_once() {
        var state = new WatchState();
        var reads = 0;

        for (var i = 0; i < 2; i++) {
            await AntigravitySubagentLinks.LinkToStartingConversation(state, Conversation, Transcript,
                _ => { reads++; return new AntigravityLineage((string?)null); }, (_, _) => throw new InvalidOperationException("posted"));
        }

        await Assert.That(reads).IsEqualTo(1);
    }
}
