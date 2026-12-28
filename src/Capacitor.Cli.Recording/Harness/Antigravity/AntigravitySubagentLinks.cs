using System.Text;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core;

namespace Capacitor.Cli.Recording.Harness.Antigravity;

/// <summary>Links Antigravity subagents to their parent: from the parent's transcript as it spawns them, and from each
/// child's own database.</summary>
internal static class AntigravitySubagentLinks {
    /// <summary>
    /// Links subagents from the parent transcript's INVOKE_SUBAGENT steps (the
    /// spawn-time signal). For each child id not already
    /// posted, POST the link once via <paramref name="post"/> (returns true on success); a failed
    /// POST is left un-posted so a later scan retries. Pure over its inputs for unit testing.
    /// </summary>
    internal static async Task ExtractAndPostSubagentLinks(
            IEnumerable<string> lines, HashSet<string> posted, Func<string, Task<bool>> post, Action<string> log) {
        foreach (var line in lines) {
            var children = AntigravitySubagents.ChildConversationIdsFromLine(line);
            if (children.Count == 0) {
                if (AntigravitySubagents.IsInvokeSubagentLine(line))
                    log("Antigravity INVOKE_SUBAGENT step had no parseable child conversationId (format drift?)");
                continue;
            }
            foreach (var child in children) {
                if (posted.Contains(child)) continue;
                if (await post(child)) posted.Add(child);   // fail-open: leave un-posted to retry
            }
        }
    }

    /// <summary>
    /// Live subagent nesting: links a subagent from its parent transcript's
    /// INVOKE_SUBAGENT steps — the spawn-time signal — rather than waiting for the child to
    /// report back. <paramref name="drainedLines"/> are the lines the watcher just drained from
    /// the parent transcript this tick. Each newly-seen child is POSTed to
    /// <c>/hooks/antigravity/subagent-link</c> and only added to <paramref name="posted"/> on
    /// success, so a failed POST retries on the next scan (fail-open — never breaks the drain
    /// loop).
    /// </summary>
    public static Task ScanAntigravitySubagentLinks(
            SubagentScanContext context, string sessionId, IReadOnlyList<string> drainedLines,
            HashSet<string> posted, CancellationToken ct) =>
        ExtractAndPostSubagentLinks(drainedLines, posted,
            child => PostAntigravitySubagentLinkAsync(context, sessionId, child, ct), context.Log);

    /// <summary>
    /// Links this conversation under the one that started it, which the conversation's own database names from its
    /// first turn. That covers what the parent transcript does not: a spawn written as a <c>GENERIC</c> step, and a
    /// <c>run_workflow</c> worker the parent names only when the workflow ends. An unreadable database or a failed
    /// post tries again on a later drain.
    /// </summary>
    public static Task LinkToStartingConversation(
            SubagentScanContext context, WatchState state, string sessionId, string transcriptPath,
            Func<string, AntigravityLineage?> readLineage, CancellationToken ct) =>
        LinkToStartingConversation(state, sessionId, transcriptPath, readLineage,
            (parent, child) => PostAntigravitySubagentLinkAsync(context, parent, child, ct));

    internal static async Task LinkToStartingConversation(
            WatchState state, string sessionId, string transcriptPath,
            Func<string, AntigravityLineage?> readLineage, Func<string, string, Task<bool>> post) {
        if (state.AntigravityParentSettled) return;

        if (AntigravityPaths.ConversationDbFromTranscript(transcriptPath) is not { } dbPath) {
            state.AntigravityParentSettled = true;
            return;
        }

        if (readLineage(dbPath) is not { } lineage) return;

        state.AntigravityParentSettled = lineage.ParentConversationId is not { } parent || await post(parent, sessionId);
    }

    static async Task<bool> PostAntigravitySubagentLinkAsync(
        SubagentScanContext context, string parentSessionId, string childId, CancellationToken ct
    ) {
        try {
            using var client  = await context.Http.ForBackgroundAsync(ct);
            var       payload = new JsonObject {
                ["hook_event_name"] = "subagent-link",
                ["session_id"]      = parentSessionId,
                ["agent_id"]        = childId,
            };
            using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp    = await client.PostWithRetryAsync($"{context.Url}/hooks/antigravity/subagent-link", content, context.Time, ct: ct);

            return resp.IsSuccessStatusCode;
        } catch (OperationCanceledException) {
            throw;
        } catch (Exception ex) {
            context.Log($"Antigravity subagent-link POST failed for child {childId}: {ex.Message}");
            return false;
        }
    }
}
