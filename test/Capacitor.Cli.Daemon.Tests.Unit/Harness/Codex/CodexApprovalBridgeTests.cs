using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Daemon.Harness.Codex;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Codex;

/// <summary>
/// <see cref="CodexApprovalBridge"/> forwards a server-initiated <c>*/requestApproval</c> to an injected
/// "ask the user" delegate and maps the decision back to codex's wire shape — always fail-closed. Tested
/// against the delegate directly (no SignalR). The security invariant: only a recognized affirmative
/// outcome carrying a known option id grants; everything else denies.
/// </summary>
public class CodexApprovalBridgeTests {
    const string AgentId  = "agent-1";
    static readonly TimeSpan LongTimeout = TimeSpan.FromSeconds(30);

    static CodexApprovalBridge Bridge(
            Func<AcpInteractionRequest, CancellationToken, Task<AcpInteractionDecision>> requestInteraction,
            TimeSpan? timeout = null) =>
        new((request, ct, _) => requestInteraction(request, ct), AgentId, NullLogger.Instance, timeout ?? LongTimeout, TimeProvider.System);

    static CodexApprovalBridge Deciding(AcpInteractionDecision decision, TimeSpan? timeout = null) =>
        Bridge((_, _) => Task.FromResult(decision), timeout);

    static AcpRequest ApprovalRequest(string method, string paramsJson) =>
        new(1, method, JsonElement.Parse(paramsJson));

    const string CommandMethod = "item/commandExecution/requestApproval";
    const string FileMethod    = "item/fileChange/requestApproval";
    const string PermsMethod   = "item/permissions/requestApproval";
    const string CommandParams = """{"threadId":"thread-1","turnId":"turn-1","itemId":"item-1"}""";

    static async Task<string?> Decision(JsonElement? result) =>
        await Task.FromResult(result is { } r && r.TryGetProperty("decision", out var d) ? d.GetString() : null);

    // ── The grant paths (positive controls) ────────────────────────────────────────────────────
    [Test]
    public async Task Command_accept_maps_to_decision_accept() {
        var bridge = Deciding(new AcpInteractionDecision("allow", "accept", "Allow", null, null, null));
        var result = await bridge.HandleAsync(ApprovalRequest(CommandMethod, CommandParams), CancellationToken.None);
        await Assert.That(await Decision(result)).IsEqualTo("accept");
    }

    [Test]
    public async Task Command_accept_for_session_maps_to_decision_acceptForSession() {
        var bridge = Deciding(new AcpInteractionDecision("allow_always", "acceptForSession", "Allow for session", null, null, null));
        var result = await bridge.HandleAsync(ApprovalRequest(CommandMethod, CommandParams), CancellationToken.None);
        await Assert.That(await Decision(result)).IsEqualTo("acceptForSession");
    }

    [Test]
    public async Task File_change_accept_maps_to_decision_accept() {
        // The file-change method name is by-convention; the suffix match must still route it.
        var bridge = Deciding(new AcpInteractionDecision("allow", "accept", "Allow", null, null, null));
        var result = await bridge.HandleAsync(ApprovalRequest(FileMethod, CommandParams), CancellationToken.None);
        await Assert.That(await Decision(result)).IsEqualTo("accept");
    }

    // ── Fail-closed paths ───────────────────────────────────────────────────────────────────────
    [Test]
    public async Task Deny_outcome_maps_to_decline() {
        var bridge = Deciding(new AcpInteractionDecision("deny", null, null, null, null, null));
        var result = await bridge.HandleAsync(ApprovalRequest(CommandMethod, CommandParams), CancellationToken.None);
        await Assert.That(await Decision(result)).IsEqualTo("decline");
    }

    [Test]
    public async Task Affirmative_outcome_with_unknown_option_id_declines() {
        // Fail-safe: an affirmative outcome whose SelectedOptionId is NOT one we offered must never grant.
        var bridge = Deciding(new AcpInteractionDecision("allow", "somethingElse", null, null, null, null));
        var result = await bridge.HandleAsync(ApprovalRequest(CommandMethod, CommandParams), CancellationToken.None);
        await Assert.That(await Decision(result)).IsEqualTo("decline");
    }

    [Test]
    public async Task Affirmative_outcome_with_null_option_id_declines() {
        var bridge = Deciding(new AcpInteractionDecision("allow", null, null, null, null, null));
        var result = await bridge.HandleAsync(ApprovalRequest(CommandMethod, CommandParams), CancellationToken.None);
        await Assert.That(await Decision(result)).IsEqualTo("decline");
    }

    [Test]
    public async Task Missing_thread_id_declines_without_asking() {
        var asked = false;
        var bridge = Bridge((_, _) => { asked = true; return Task.FromResult(new AcpInteractionDecision("allow", "accept", null, null, null, null)); });
        var result = await bridge.HandleAsync(ApprovalRequest(CommandMethod, """{"itemId":"item-1"}"""), CancellationToken.None);
        await Assert.That(await Decision(result)).IsEqualTo("decline");
        await Assert.That(asked).IsFalse(); // never correlated → never forwarded to a human
    }

    [Test]
    public async Task Timeout_declines() {
        var bridge = Bridge(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return default; }, TimeSpan.FromMilliseconds(50));
        var result = await bridge.HandleAsync(ApprovalRequest(CommandMethod, CommandParams), CancellationToken.None);
        await Assert.That(await Decision(result)).IsEqualTo("decline");
    }

    /// <summary>The wait is ended by the bridge's own deadline, which the delegate is handed, so the server is told the
    /// request timed out; a caller's cancellation leaves the deadline untouched.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_delegate_learns_whether_the_bridges_deadline_ended_the_wait(bool timesOut) {
        using var caller = new CancellationTokenSource();
        var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new CodexApprovalBridge(async (_, ct, deadline) => {
                try { await Task.Delay(Timeout.Infinite, ct); } finally { ended.TrySetResult(deadline.IsCancellationRequested); }
                return default;
            }, AgentId, NullLogger.Instance, timesOut ? TimeSpan.FromMilliseconds(50) : LongTimeout, TimeProvider.System);

        var handled = bridge.HandleAsync(ApprovalRequest(CommandMethod, CommandParams), caller.Token);
        if (!timesOut) caller.CancelAfter(50);

        await Assert.That(await Decision(await handled)).IsEqualTo("decline");
        await Assert.That(await ended.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(timesOut);
    }

    [Test]
    public async Task Oversized_timeout_is_clamped_and_does_not_throw() {
        // A misconfigured huge timeout must not throw at CancelAfter (which caps ~24.8 days) — the ctor
        // clamps it, so the normal accept path still works.
        var bridge = Bridge((_, _) => Task.FromResult(new AcpInteractionDecision("allow", "accept", null, null, null, null)),
            timeout: TimeSpan.FromDays(100));
        var result = await bridge.HandleAsync(ApprovalRequest(CommandMethod, CommandParams), CancellationToken.None);
        await Assert.That(await Decision(result)).IsEqualTo("accept");
    }

    [Test]
    public async Task Delegate_throwing_declines_never_errors() {
        var bridge = Bridge((_, _) => throw new InvalidOperationException("boom"));
        var result = await bridge.HandleAsync(ApprovalRequest(CommandMethod, CommandParams), CancellationToken.None);
        await Assert.That(await Decision(result)).IsEqualTo("decline"); // valid body, not a JSON-RPC error
    }

    // ── Permissions grant shape ({permissions,scope}, not {decision}) ────────────────────────────
    [Test]
    public async Task Permissions_grant_accept_echoes_requested_profile() {
        var bridge = Deciding(new AcpInteractionDecision("allow", "accept", null, null, null, null));
        const string paramsJson = """{"threadId":"thread-1","itemId":"item-1","permissions":{"network":{"allowed":true}}}""";
        var result = await bridge.HandleAsync(ApprovalRequest(PermsMethod, paramsJson), CancellationToken.None);

        await Assert.That(result).IsNotNull();
        var r = result!.Value;
        await Assert.That(r.TryGetProperty("decision", out _)).IsFalse();
        await Assert.That(r.GetProperty("scope").GetString()).IsEqualTo("turn");
        await Assert.That(r.GetProperty("permissions").GetProperty("network").GetProperty("allowed").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task Permissions_grant_deny_returns_empty_grant_not_a_decision() {
        var bridge = Deciding(new AcpInteractionDecision("deny", null, null, null, null, null));
        const string paramsJson = """{"threadId":"thread-1","itemId":"item-1","permissions":{"network":{"allowed":true}}}""";
        var result = await bridge.HandleAsync(ApprovalRequest(PermsMethod, paramsJson), CancellationToken.None);

        var r = result!.Value;
        await Assert.That(r.TryGetProperty("decision", out _)).IsFalse();          // never the malformed decision shape
        await Assert.That(r.GetProperty("permissions").EnumerateObject().Any()).IsFalse(); // empty grant
        await Assert.That(r.GetProperty("scope").GetString()).IsEqualTo("turn");
    }

    [Test]
    public async Task Permissions_grant_accept_over_non_object_profile_falls_to_empty_deny() {
        // Even an affirmative decision must not grant a profile we can't read back as an object — echoing
        // {} at the affirmative "session" scope could over-grant if the server treats it as defaults.
        var bridge = Deciding(new AcpInteractionDecision("allow", "accept", null, null, null, null));
        const string paramsJson = """{"threadId":"thread-1","itemId":"item-1","permissions":"all"}"""; // non-object profile
        var result = await bridge.HandleAsync(ApprovalRequest(PermsMethod, paramsJson), CancellationToken.None);

        var r = result!.Value;
        await Assert.That(r.GetProperty("permissions").EnumerateObject().Any()).IsFalse(); // empty, not the string
        await Assert.That(r.GetProperty("scope").GetString()).IsEqualTo("turn");           // deny scope, never "session"
    }

    // ── What the person approving is shown ───────────────────────────────────────────────────────
    static async Task<(AcpInteractionRequest Shown, string? Decision)> Show(
            string method, string paramsJson, Action<CodexApprovalBridge>? observe = null) {
        AcpInteractionRequest? shown = null;
        var bridge = Bridge((request, _) => {
            shown = request;
            return Task.FromResult(new AcpInteractionDecision("allow", "accept", "Allow", null, null, null));
        });
        observe?.Invoke(bridge);
        var result = await bridge.HandleAsync(ApprovalRequest(method, paramsJson), CancellationToken.None);
        return (shown!.Value, await Decision(result));
    }

    static string? Input(AcpInteractionRequest shown, string property) => shown.ToolInput?.Str(property);

    static JsonElement Changes(string json) => JsonElement.Parse(json);

    /// The card reads a command the way Codex's hook names it, and the answer still goes back on the request.
    [Test]
    public async Task A_command_approval_shows_the_script_it_runs_as_a_shell_command() {
        var (shown, decision) = await Show(CommandMethod, """
            {"threadId":"thread-1","turnId":"turn-1","itemId":"item-1","startedAtMs":1,
             "command":"/bin/bash -lc 'touch kcap-permission-check'","cwd":"/wt","reason":"Create the marker"}
            """);

        await Assert.That(shown.ToolName).IsEqualTo("Bash");
        await Assert.That(Input(shown, "command")).IsEqualTo("touch kcap-permission-check");
        await Assert.That(Input(shown, "cwd")).IsEqualTo("/wt");
        await Assert.That(Input(shown, "description")).IsEqualTo("Create the marker");
        await Assert.That(shown.ToolCallId).IsEqualTo("item-1");
        await Assert.That(decision).IsEqualTo("accept");
    }

    /// Codex 0.163.0's approval for an escalated <c>exec_command</c>, as it sent it: it names the app-server's own
    /// host as the <c>local</c> environment.
    [Test]
    public async Task A_command_approval_codex_sends_for_its_own_host_shows_the_script_it_runs() {
        var (shown, decision) = await Show(CommandMethod, """
            {"kind":"command","threadId":"01a216ef-9fda-7af0-be13-5298273d89f8","turnId":"01a216ef-9ff9-7521-98a6-f510652ca35b",
             "itemId":"call_scripted_1","startedAtMs":1795681132581,"environmentId":"local","reason":"Check the permission card",
             "command":"/bin/zsh -lc 'touch kcap-permission-check'","cwd":"/wt",
             "commandActions":[{"type":"unknown","command":"touch kcap-permission-check"}],
             "proposedExecpolicyAmendment":["touch","kcap-permission-check"],
             "availableDecisions":["accept",{"acceptWithExecpolicyAmendment":{"execpolicy_amendment":["touch","kcap-permission-check"]}},"cancel"]}
            """);

        await Assert.That(shown.ToolName).IsEqualTo("Bash");
        await Assert.That(Input(shown, "command")).IsEqualTo("touch kcap-permission-check");
        await Assert.That(Input(shown, "cwd")).IsEqualTo("/wt");
        await Assert.That(Input(shown, "description")).IsEqualTo("Check the permission card");
        await Assert.That(decision).IsEqualTo("accept");
    }

    /// Input for a running command, a network grant or another environment asks for more than the command text says.
    [Test]
    [Arguments("""{"threadId":"thread-1","itemId":"item-1","command":"cat","kind":"writeStdin"}""")]
    [Arguments("""{"threadId":"thread-1","itemId":"item-1","command":"curl x","networkApprovalContext":{"host":"x","protocol":"https"}}""")]
    [Arguments("""{"threadId":"thread-1","itemId":"item-1","command":"ls","environmentId":"remote"}""")]
    [Arguments("""{"threadId":"thread-1","itemId":"item-1","command":"ls","environmentId":"devbox"}""")]
    [Arguments("""{"threadId":"thread-1","itemId":"item-1","command":"ls","environmentId":"LOCAL"}""")]
    [Arguments("""{"threadId":"thread-1","itemId":"item-1","command":"ls","environmentId":1}""")]
    [Arguments("""{"kind":"writeStdin","threadId":"thread-1","itemId":"item-1","command":"cat","environmentId":"local"}""")]
    [Arguments("""{"threadId":"thread-1","itemId":"item-1","command":"curl x","environmentId":"local","networkApprovalContext":{"host":"x","protocol":"https"}}""")]
    public async Task A_command_approval_asking_for_more_than_its_command_is_shown_as_it_came(string paramsJson) {
        var (shown, _) = await Show(CommandMethod, paramsJson);

        await Assert.That(shown.ToolName).IsEqualTo("commandExecution");
        await Assert.That(Input(shown, "threadId")).IsEqualTo("thread-1");
    }

    [Test]
    public async Task A_one_file_edit_shows_the_file_and_its_lines() {
        var (shown, decision) = await Show(FileMethod, """{"threadId":"thread-1","itemId":"fc-1","reason":"Fix the greeting"}""",
            bridge => bridge.FileChanges.Observe("fc-1", Changes("""
                [{"path":"/wt/src/a.txt","kind":{"type":"update","move_path":null},"diff":"@@ -1,2 +1,2 @@\n keep\n-hello\n+goodbye\n"}]
                """)));

        await Assert.That(shown.ToolName).IsEqualTo("Edit");
        await Assert.That(Input(shown, "file_path")).IsEqualTo("/wt/src/a.txt");
        await Assert.That(Input(shown, "old_string")).IsEqualTo("keep\nhello");
        await Assert.That(Input(shown, "new_string")).IsEqualTo("keep\ngoodbye");
        await Assert.That(Input(shown, "description")).IsEqualTo("Fix the greeting");
        await Assert.That(decision).IsEqualTo("accept");
    }

    [Test]
    public async Task An_edit_in_several_places_shows_each_one() {
        var (shown, _) = await Show(FileMethod, """{"threadId":"thread-1","itemId":"fc-1"}""",
            bridge => bridge.FileChanges.Observe("fc-1", Changes("""
                [{"path":"/wt/a.txt","kind":{"type":"update"},"diff":"--- a.txt\n+++ a.txt\n@@ -1 +1 @@\n-one\n+uno\n@@ -9 +9 @@\n-nine\n+nueve\n\\ No newline at end of file\n"}]
                """)));

        await Assert.That(shown.ToolName).IsEqualTo("MultiEdit");
        await Assert.That(Input(shown, "file_path")).IsEqualTo("/wt/a.txt");
        var edits = shown.ToolInput!.Value.GetProperty("edits").EnumerateArray()
            .Select(e => $"{e.Str("old_string")}>{e.Str("new_string")}");
        await Assert.That(string.Join("|", edits)).IsEqualTo("one>uno|nine>nueve");
    }

    [Test]
    public async Task A_new_file_shows_as_a_write_of_its_content() {
        var (shown, _) = await Show(FileMethod, """{"threadId":"thread-1","itemId":"fc-1"}""",
            bridge => bridge.FileChanges.Observe("fc-1", Changes("""[{"path":"/wt/new.txt","kind":{"type":"add"},"diff":"hello\nworld\n"}]""")));

        await Assert.That(shown.ToolName).IsEqualTo("Write");
        await Assert.That(Input(shown, "file_path")).IsEqualTo("/wt/new.txt");
        await Assert.That(Input(shown, "content")).IsEqualTo("hello\nworld\n");
    }

    static string ShownPaths(AcpInteractionRequest shown) =>
        string.Join(",", shown.ToolInput!.Value.GetProperty("changes").EnumerateArray().Select(c => c.Str("path")));

    /// A change one file cannot show — several files, a delete, a rename — is shown as the patch it is, naming every
    /// path it touches.
    [Test]
    [Arguments("""[{"path":"/wt/a.txt","kind":{"type":"update"},"diff":"@@ -1 +1 @@\n-a\n+b\n"},{"path":"/wt/b.txt","kind":{"type":"add"},"diff":"x"}]""", "/wt/a.txt,/wt/b.txt")]
    [Arguments("""[{"path":"/wt/gone.txt","kind":{"type":"delete"},"diff":"old\n"}]""", "/wt/gone.txt")]
    [Arguments("""[{"path":"/wt/a.txt","kind":{"type":"update","move_path":"/wt/b.txt"},"diff":""}]""", "/wt/a.txt")]
    public async Task A_change_one_file_cannot_show_is_shown_as_the_patch(string changes, string paths) {
        var (shown, _) = await Show(FileMethod, """{"threadId":"thread-1","itemId":"fc-1","reason":"Tidy up"}""",
            bridge => bridge.FileChanges.Observe("fc-1", Changes(changes)));

        await Assert.That(shown.ToolName).IsEqualTo("apply_patch");
        await Assert.That(Input(shown, "description")).IsEqualTo("Tidy up");
        await Assert.That(ShownPaths(shown)).IsEqualTo(paths);
    }

    /// An edit that only drops a final newline or turns CRLF into LF would read as no change in an Edit card, so the
    /// raw diff goes instead.
    static Task<(AcpInteractionRequest Shown, string? Decision)> ShowEdit(string diff) {
        var changes = new JsonArray(new JsonObject { ["path"] = "/wt/a.txt", ["kind"] = new JsonObject { ["type"] = "update" }, ["diff"] = diff });
        return Show(FileMethod, """{"threadId":"thread-1","itemId":"fc-1"}""",
            bridge => bridge.FileChanges.Observe("fc-1", Changes(changes.ToJsonString())));
    }

    [Test]
    [Arguments("@@ -1 +1 @@\n-hello\n\\ No newline at end of file\n+hello\n")]
    [Arguments("@@ -1,2 +1,2 @@\n-a\r\n+a\n b\n")]
    [Arguments("@@ -1 +1 @@\n-a\r\n+a\n")]
    public async Task An_edit_its_lines_cannot_show_carries_the_raw_diff(string diff) {
        var (shown, _) = await ShowEdit(diff);

        await Assert.That(shown.ToolName).IsEqualTo("apply_patch");
        await Assert.That(shown.ToolInput!.Value.GetProperty("changes")[0].Str("diff")).IsEqualTo(diff);
    }

    /// The control for the case above: a line ending changed along with the text still shows the text.
    [Test]
    public async Task An_edit_that_also_changes_a_line_ending_still_shows_its_lines() {
        var (shown, _) = await ShowEdit("@@ -1 +1 @@\n-a\r\n+b\n");

        await Assert.That(shown.ToolName).IsEqualTo("Edit");
        await Assert.That(Input(shown, "new_string")).IsEqualTo("b");
    }

    /// A grant root asks for writes under it for the rest of the session, so even a one-file edit names the root, with
    /// its scope at both ends of the description however long the root is.
    [Test]
    [Arguments("/wt")]
    [Arguments("/Users/someone/dev/a-rather-long-organisation/a-rather-long-repository/.capacitor/worktrees/happy-book")]
    public async Task A_grant_beyond_the_edit_names_its_root_and_how_long_it_lasts(string root) {
        var (shown, _) = await Show(FileMethod, $$"""{"threadId":"thread-1","itemId":"fc-1","reason":"Fix the build","grantRoot":"{{root}}"}""",
            bridge => bridge.FileChanges.Observe("fc-1", Changes($$"""[{"path":"{{root}}/a.txt","kind":{"type":"update"},"diff":"@@ -1 +1 @@\n-a\n+b\n"}]""")));

        await Assert.That(shown.ToolName).IsEqualTo("apply_patch");
        await Assert.That(Input(shown, "grant_root")).IsEqualTo(root);
        await Assert.That(Input(shown, "description")).IsEqualTo($"Write under {root} for the rest of the session");
        await Assert.That(Input(shown, "reason")).IsEqualTo("Fix the build");
        await Assert.That(ShownPaths(shown)).IsEqualTo($"{root}/a.txt");
    }

    /// Until an edit's changes are known the card cannot say what it is — an empty patch would read as no change — but
    /// a grant it asks for is still named.
    [Test]
    public async Task A_change_whose_files_are_not_yet_known_is_shown_as_it_came_naming_its_grant() {
        var (shown, _) = await Show(FileMethod, """{"threadId":"thread-1","itemId":"fc-1","reason":"Fix the build","grantRoot":"/wt"}""");

        await Assert.That(shown.ToolName).IsEqualTo("fileChange");
        await Assert.That(Input(shown, "itemId")).IsEqualTo("fc-1");
        await Assert.That(Input(shown, "grant_root")).IsEqualTo("/wt");
        await Assert.That(Input(shown, "description")).IsEqualTo("Write under /wt for the rest of the session");
        await Assert.That(Input(shown, "reason")).IsEqualTo("Fix the build");
    }

    // ── MCP tool calls: Codex asks through an elicitation marked as a tool approval ───────────────
    const string ElicitationMethod = "mcpServer/elicitation/request";

    const string StandardQuestion  = """Allow the kcap-flows MCP server to run tool \"start_flow\"?""";

    static string McpToolCall(string persist = """["session","always"]""", string kind = "mcp_tool_call", string properties = "{}", string thread = "\"thread-1\"",
            string message = StandardQuestion, string environment = "null", string mode = "form", string extraMeta = "", string turn = "\"turn-1\"") => $$"""
        {"threadId":{{thread}},"turnId":{{turn}},"serverName":"kcap-flows","environmentId":{{environment}},"mode":"{{mode}}",
         "_meta":{ {{extraMeta}} "codex_approval_kind":"{{kind}}","persist":{{persist}},"tool_name":"start_flow",
                  "tool_annotations":{"readOnlyHint":false,"openWorldHint":true},
                  "tool_description":"Start a flow.","tool_params":{"definition_id":"spec-review"} },
         "message":"{{message}}",
         "requestedSchema":{"type":"object","properties": {{properties}} } }
        """;

    static string? ActionOf(JsonElement? result) => result?.Str("action");

    [Test]
    public async Task An_mcp_tool_approval_shows_the_tool_with_its_arguments_and_accepts_once() {
        AcpInteractionRequest? shown = null;
        var bridge = Bridge((request, _) => {
            shown = request;
            return Task.FromResult(new AcpInteractionDecision("allow", "accept", "Allow", null, null, null));
        });

        var result = await bridge.HandleAsync(ApprovalRequest(ElicitationMethod, McpToolCall()), CancellationToken.None);

        await Assert.That(shown!.Value.Kind).IsEqualTo("permission");
        await Assert.That(shown.Value.AcpSessionId).IsEqualTo("thread-1");
        await Assert.That(shown.Value.ToolName).IsEqualTo("mcp__kcap-flows__start_flow");
        await Assert.That(Input(shown.Value, "definition_id")).IsEqualTo("spec-review");
        await Assert.That(ActionOf(result)).IsEqualTo("accept");
        await Assert.That(result!.Value.Obj("_meta")).IsNull();
    }

    [Test]
    public async Task Allowing_an_mcp_tool_for_the_session_asks_codex_to_remember_it_for_the_session_only() {
        var bridge = Deciding(new AcpInteractionDecision("allow_always", "acceptForSession", null, null, null, null));
        var result = await bridge.HandleAsync(ApprovalRequest(ElicitationMethod, McpToolCall()), CancellationToken.None);

        await Assert.That(ActionOf(result)).IsEqualTo("accept");
        await Assert.That(result!.Value.Obj("_meta")?.Str("persist")).IsEqualTo("session");
    }

    [Test]
    [Arguments("""["session","always"]""", true)]
    [Arguments("\"session\"", true)]
    [Arguments("""["always"]""", false)]
    [Arguments("null", false)]
    public async Task An_mcp_tool_is_allowed_for_the_session_only_where_codex_offers_it(string persist, bool offered) {
        AcpInteractionRequest? shown = null;
        var bridge = Bridge((request, _) => {
            shown = request;
            return Task.FromResult(new AcpInteractionDecision("allow_always", "acceptForSession", null, null, null, null));
        });

        var result = await bridge.HandleAsync(ApprovalRequest(ElicitationMethod, McpToolCall(persist)), CancellationToken.None);

        await Assert.That(shown!.Value.Options!.Any(o => o.OptionId == "acceptForSession")).IsEqualTo(offered);
        await Assert.That(ActionOf(result)).IsEqualTo(offered ? "accept" : "decline");
    }

    [Test]
    [Arguments("deny", "decline")]
    [Arguments("allow", "somethingElse")]
    [Arguments("answered", "accept")]
    public async Task An_mcp_tool_approval_without_a_recognized_yes_declines(string outcome, string option) {
        var bridge = Deciding(new AcpInteractionDecision(outcome, option, null, null, null, null));
        var result = await bridge.HandleAsync(ApprovalRequest(ElicitationMethod, McpToolCall()), CancellationToken.None);
        await Assert.That(ActionOf(result)).IsEqualTo("decline");
    }

    [Test]
    public async Task An_mcp_tool_approval_that_times_out_declines() {
        var bridge = Bridge(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return default; }, TimeSpan.FromMilliseconds(50));
        var result = await bridge.HandleAsync(ApprovalRequest(ElicitationMethod, McpToolCall()), CancellationToken.None);
        await Assert.That(ActionOf(result)).IsEqualTo("decline");
    }

    /// Codex forwards a server's own form with its _meta untouched, and names a scoped registration only beside the
    /// server name: the person sees what the card's name does not say, and a yes holds for this once.
    [Test]
    [Arguments("Delete the production index?", "null", "", "\"turn-1\"")]
    [Arguments(StandardQuestion, "\"prod\"", "", "\"turn-1\"")]
    [Arguments(StandardQuestion, "null", "\"codex_conversation_grant\":true,", "\"turn-1\"")]
    [Arguments(StandardQuestion, "null", "", "null")]
    public async Task A_question_beyond_the_named_tool_is_shown_as_asked_and_allowed_only_once(string message, string environment, string extraMeta, string turn) {
        AcpInteractionRequest? shown = null;
        var bridge = Bridge((request, _) => {
            shown = request;
            return Task.FromResult(new AcpInteractionDecision("allow", "accept", null, null, null, null));
        });

        var result = await bridge.HandleAsync(ApprovalRequest(ElicitationMethod,
            McpToolCall(message: message, environment: environment, extraMeta: extraMeta, turn: turn)), CancellationToken.None);

        await Assert.That(ActionOf(result)).IsEqualTo("accept");
        await Assert.That(shown!.Value.ToolName).IsEqualTo("mcp__kcap-flows__start_flow");
        await Assert.That(Input(shown.Value, "description")).IsEqualTo(message.Replace("\\\"", "\""));
        await Assert.That(Input(shown.Value, "environment")).IsEqualTo(environment == "null" ? null : "prod");
        await Assert.That(shown.Value.ToolInput?.Obj("arguments")?.Str("definition_id")).IsEqualTo("spec-review");
        await Assert.That(shown.Value.Options!.Any(o => o.OptionId == "acceptForSession")).IsFalse();
    }

    [Test]
    [Arguments("docs", "prod__search")]
    [Arguments("docs__prod", "search")]
    [Arguments("docs", "_search")]
    [Arguments("docs_", "search")]
    public async Task Names_that_join_into_the_same_card_name_are_shown_apart(string server, string tool) {
        var (shown, _) = await Show(ElicitationMethod, $$$"""
            {"threadId":"thread-1","turnId":"turn-1","serverName":"{{{server}}}","mode":"form",
             "_meta":{"codex_approval_kind":"mcp_tool_call","tool_name":"{{{tool}}}","tool_params":{"q":"x"} },
             "message":"Allow the docs__prod MCP server to run tool \"search\"?",
             "requestedSchema":{"type":"object","properties":{} } }
            """);

        await Assert.That(shown.ToolName).IsEqualTo($"mcp__{server}__{tool} (server \"{server}\", tool \"{tool}\")");
        await Assert.That(Input(shown, "server")).IsEqualTo(server);
        await Assert.That(Input(shown, "tool")).IsEqualTo(tool);
        await Assert.That(shown.ToolInput?.Obj("arguments")?.Str("q")).IsEqualTo("x");
    }

    [Test]
    [Arguments("url", "")]
    [Arguments("form", "\"codex_requires_user_input\":true,")]
    public async Task An_elicitation_that_needs_more_than_a_yes_declines_without_asking(string mode, string extraMeta) {
        var asked = false;
        var bridge = Bridge((_, _) => { asked = true; return Task.FromResult(new AcpInteractionDecision("allow", "accept", null, null, null, null)); });

        var result = await bridge.HandleAsync(
            ApprovalRequest(ElicitationMethod, McpToolCall(mode: mode, extraMeta: extraMeta)), CancellationToken.None);

        await Assert.That(ActionOf(result)).IsEqualTo("decline");
        await Assert.That(asked).IsFalse();
    }

    /// A form asking for input, or one of another kind, has no answer a yes/no card can give.
    [Test]
    [Arguments("mcp_tool_call", """{"name":{"type":"string"}}""", "\"thread-1\"")]
    [Arguments("something_else", "{}", "\"thread-1\"")]
    [Arguments("mcp_tool_call", "{}", "null")]
    public async Task An_elicitation_a_card_cannot_answer_declines_without_asking(string kind, string properties, string thread) {
        var asked = false;
        var bridge = Bridge((_, _) => { asked = true; return Task.FromResult(new AcpInteractionDecision("allow", "accept", null, null, null, null)); });

        var result = await bridge.HandleAsync(
            ApprovalRequest(ElicitationMethod, McpToolCall(kind: kind, properties: properties, thread: thread)), CancellationToken.None);

        await Assert.That(ActionOf(result)).IsEqualTo("decline");
        await Assert.That(asked).IsFalse();
    }

    // ── Non-approval requests keep the always-decline shapes ─────────────────────────────────────
    [Test]
    public async Task Elicitation_request_declines_with_action_shape() {
        var bridge = Deciding(new AcpInteractionDecision("allow", "accept", null, null, null, null));
        var result = await bridge.HandleAsync(ApprovalRequest("session/elicitation/create", """{"threadId":"t"}"""), CancellationToken.None);
        await Assert.That(result!.Value.GetProperty("action").GetString()).IsEqualTo("decline");
    }

    [Test]
    public async Task Unknown_server_request_declines_with_decision_shape() {
        var bridge = Deciding(new AcpInteractionDecision("allow", "accept", null, null, null, null));
        var result = await bridge.HandleAsync(ApprovalRequest("some/other/method", """{"threadId":"t"}"""), CancellationToken.None);
        await Assert.That(await Decision(result)).IsEqualTo("decline");
    }
}
