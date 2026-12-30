using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;

namespace Capacitor.Cli;

/// <summary>
/// Builds the SessionStart "work items" nudge fragment: short standing guidance telling the agent it
/// is in a recorded kcap session and that it should register the session with its work item.
///
/// <para>Unlike the team-memory index and judge-fact guidelines, this nudge takes no server round-trip
/// and no lease of its own: it is a function of the current session id and the entitlements already
/// cached from earlier responses. It is therefore composed at the output layer
/// (<see cref="SessionStartMemory.SessionStartMemoryOutputAdapters"/>), AFTER the lease-gated
/// memory/guidelines fragment is decided, so its presence can never change the acquire/complete/retry
/// state of those lanes — a cache READ preserves that, which a fetch would not.</para>
///
/// <para>The current session id is rendered verbatim so a harness without an ambient
/// <c>KCAP_SESSION_ID</c> can pass it to <c>declare_work_item</c> explicitly. Returns <c>null</c> when
/// there is no usable session id, so the caller emits nothing.</para>
/// </summary>
static class WorkItemsNudgeEmitter {
    /// <summary>Upper bound on the rendered session id — a defensive guard mirroring the memory
    /// emitter's scalar cap, so a malformed hook payload can't inject an unbounded string.</summary>
    const int MaxSessionIdLength = 256;

    /// <summary>
    /// Resolves the nudge fragment for a harness: <c>null</c> (emit nothing) when the user opted out
    /// (<c>disable_workitems_nudge</c>), when the tenant's plan does not include Work Items, when
    /// <c>kcap-workitems</c> is not materialized in that harness's config (fail-closed availability
    /// gate), or when there is no usable session id; otherwise the built nudge.
    /// <paramref name="codexConfigPath"/> is the availability gate's test seam and is null in production.
    ///
    /// <para><paramref name="plan"/> is the last answer the server gave, not a live one — the nudge
    /// still takes no round trip of its own. Unknown entitlements allow the nudge, so an offline
    /// machine or a server predating the header behaves as it does today; the cost of that is one
    /// stale nudge across a plan change, against a nag on every session.</para>
    /// </summary>
    public static string? Resolve(HarnessId harness, string? sessionId, bool optedOut,
                                  HarnessRegistry harnesses, PlanEntitlements plan,
                                  string? codexConfigPath = null, SessionStartAudience? audience = null) {
        if (optedOut) return null;
        if (!plan.Allows(PlanFeature.WorkItems)) return null;
        if (!ToolsRegisteredFor(harness, harnesses, codexConfigPath, audience)) return null;
        return Build(sessionId);
    }

    /// <summary>Whether the harness has the <c>kcap-workitems</c> tools to call — fail closed, so
    /// guidance naming them is never shown to an agent that cannot reach them.</summary>
    public static bool ToolsRegisteredFor(HarnessId harness, HarnessRegistry harnesses,
                                          string? codexConfigPath = null, SessionStartAudience? audience = null) =>
        McpServerNudgeAvailability.IsRegisteredFor(harness, harnesses, "kcap-workitems", codexConfigPath, audience);

    public static string? Build(string? sessionId) {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        var id = sessionId.Trim();
        if (id.Length is 0 or > MaxSessionIdLength) return null;
        // The id is rendered verbatim inside a Markdown code span and into agent context. Reject one
        // carrying a backtick or any control char (newline, CR, tab, …) — it would break the code span
        // or smuggle formatting/instructions. A well-formed id (uuid, hex, or a file path — Pi's id)
        // passes untouched; a pathological one just suppresses the nudge (fail-safe).
        foreach (var c in id)
            if (c == '`' || char.IsControl(c)) return null;

        return
            "## Work items\n" +
            $"You are in a recorded kcap session (id: `{id}`). When you start work, " +
            "check with the kcap-workitems MCP tool `get_session_work_items` whether this session is already on " +
            "its work item. If it is not, call `declare_work_item`: `work_item_id` joins an existing item or " +
            "part, and `new_title` creates an item, ONLY when none exists for this work. Never invent an id. " +
            "Undo a wrong attach with `detach_work_item`. These tools cannot declare parts or dependencies or " +
            "merge items; a person does that in kcap, so tell the user when you find a duplicate. " +
            "If a tool cannot resolve the session automatically, pass `session_id` explicitly.";
    }
}
