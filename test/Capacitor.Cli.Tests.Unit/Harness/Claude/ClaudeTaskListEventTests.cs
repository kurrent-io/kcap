using System.Text.Json.Nodes;
using Capacitor.Cli.Harness.Claude;

namespace Capacitor.Cli.Tests.Unit.Harness.Claude;

public class ClaudeTaskListEventTests {
    const string Sid = "5b5e2030-4a20-4690-b853-5e874f88712c";

    static string Payload(string tool, JsonObject? input = null, string? agentId = null) {
        var hook = new JsonObject {
            ["hook_event_name"] = "PostToolUse", ["session_id"] = Sid, ["tool_name"] = tool,
            ["tool_input"]      = input ?? new JsonObject(),
        };
        if (agentId is not null) hook["agent_id"] = agentId;
        return hook.ToJsonString();
    }

    [Test]
    [Arguments("TaskCreate")]
    [Arguments("TaskUpdate")]
    [Arguments("TodoWrite")]
    public async Task The_harness_task_list_is_not_a_plan_moment(string tool) {
        await Assert.That(ClaudeTaskListEvent.Parse(Payload(tool, new JsonObject { ["status"] = "completed" }))).IsNull();
    }

    [Test]
    [Arguments("mcp__plugin_kcap_kcap-plans__set_plan_tasks")]
    [Arguments("mcp__kcap-plans__update_plan_task")]
    public async Task A_kcap_plans_task_write_is_a_plan(string tool) {
        await Assert.That(ClaudeTaskListEvent.Parse(Payload(tool))?.Kind).IsEqualTo(ClaudeTaskListEvent.Moment.PlanWritten);
    }

    [Test]
    [Arguments("mcp__kcap-plans__get_plan")]
    [Arguments("mcp__kcap-plans__declare_plan_document")]
    public async Task Reading_the_plan_or_declaring_a_document_writes_no_tasks(string tool) {
        await Assert.That(ClaudeTaskListEvent.Parse(Payload(tool))).IsNull();
    }

    [Test]
    public async Task A_subagent_call_is_ignored() {
        await Assert.That(ClaudeTaskListEvent.Parse(Payload("mcp__kcap-plans__set_plan_tasks", agentId: "a1"))).IsNull();
    }

    [Test]
    public async Task A_Bash_append_to_the_ledger_is_a_ledger_moment() {
        var started = ClaudeTaskListEvent.Parse(Payload("Bash", new JsonObject {
            ["command"] = "S=/tmp/x; printf '# SDD ledger — plan: %s/plan.md\\n' \"$S\" > \"$S/progress.md\""
        }));
        var finished = ClaudeTaskListEvent.Parse(Payload("Bash", new JsonObject {
            ["command"] = "git commit -q -m \"Add CI\" && echo \"Task 4: complete (commits 480bc9b..)\" >> \"$S/progress.md\""
        }));

        await Assert.That(started?.Kind).IsEqualTo(ClaudeTaskListEvent.Moment.Created);
        await Assert.That(started?.FromLedger).IsTrue();
        await Assert.That(finished?.Kind).IsEqualTo(ClaudeTaskListEvent.Moment.Completed);
    }

    [Test]
    public async Task A_Write_or_Edit_counts_only_on_the_ledger_file() {
        var ledger = ClaudeTaskListEvent.Parse(Payload("Edit", new JsonObject {
            ["file_path"] = "/repo/.superpowers/x/progress.md", ["old_string"] = "a", ["new_string"] = "Task 1: complete"
        }));
        var other = ClaudeTaskListEvent.Parse(Payload("Write", new JsonObject { ["file_path"] = "/repo/README.md", ["content"] = "complete" }));

        await Assert.That(ledger?.Kind).IsEqualTo(ClaudeTaskListEvent.Moment.Completed);
        await Assert.That(ledger?.FromLedger).IsTrue();
        await Assert.That(other).IsNull();
    }

    [Test]
    [Arguments("cat \"$S/progress.md\"")]
    [Arguments("tail -5 progress.md && git log --oneline -3")]
    public async Task Reading_the_ledger_is_not_writing_it(string command) {
        await Assert.That(ClaudeTaskListEvent.Parse(Payload("Bash", new JsonObject { ["command"] = command }))).IsNull();
    }

    [Test]
    [Arguments("git commit -m \"complete refactor\" && echo \"Task 2: in progress\" >> \"$S/progress.md\"")]
    [Arguments("printf 'Task 1: pending\\n' >> progress.md; echo completed")]
    public async Task Only_a_finished_task_entry_completes(string command) {
        await Assert.That(ClaudeTaskListEvent.Parse(Payload("Bash", new JsonObject { ["command"] = command }))?.Kind)
            .IsEqualTo(ClaudeTaskListEvent.Moment.Created);
    }

    [Test]
    public async Task A_tee_into_the_ledger_is_a_write() {
        await Assert.That(ClaudeTaskListEvent.Parse(Payload("Bash", new JsonObject { ["command"] = "echo 'Task 3: complete' | tee -a \"$S/progress.md\"" }))?.Kind)
            .IsEqualTo(ClaudeTaskListEvent.Moment.Completed);
    }

    /// A Bash call's matching is exactly what it was before PowerShell was read as a shell: a quoted
    /// destination holding a space is not matched, because the Bash rule never matched it. Widening the
    /// shared rule would have changed Bash on macOS and Linux, where nothing about this batch applies.
    [Test]
    public async Task A_Bash_append_to_a_quoted_path_with_a_space_is_not_matched() {
        var evt = ClaudeTaskListEvent.Parse(Payload("Bash", new JsonObject {
            ["command"] = "echo 'Task 4: complete' >> '/tmp/My Repo/progress.md'"
        }));

        await Assert.That(evt?.FromLedger).IsNotEqualTo(true);
    }

    /// Claude Code's shell on Windows is `PowerShell`, where `>>` appends a ledger line as it does in
    /// Bash: a ledger written from one is still a plan moment. A quoted destination may hold a space.
    [Test]
    [Arguments("git commit -q -m \"Add CI\"; echo \"Task 4: complete\" >> progress.md")]
    [Arguments(@"echo 'Task 4: complete' >> 'C:\My Repo\progress.md'")]
    public async Task A_PowerShell_append_to_the_ledger_is_a_ledger_moment(string command) {
        var evt = ClaudeTaskListEvent.Parse(Payload("PowerShell", new JsonObject { ["command"] = command }));

        await Assert.That(evt?.Kind).IsEqualTo(ClaudeTaskListEvent.Moment.Completed);
        await Assert.That(evt?.FromLedger).IsTrue();
    }

    [Test]
    [Arguments("mcp__kcap-plans__set_plan_tasks", "")]
    [Arguments("Bash", "echo 'Task 1: complete' >> progress.md")]
    public async Task A_failed_call_is_ignored(string tool, string command) {
        var hook = JsonNode.Parse(Payload(tool, new JsonObject { ["command"] = command }))!.AsObject();
        hook["tool_response"] = new JsonObject { ["isError"] = true };

        await Assert.That(ClaudeTaskListEvent.Parse(hook.ToJsonString())).IsNull();
    }

    /// A backup beside the ledger is not the ledger: `progress.md.bak` ends in a different name.
    [Test]
    [Arguments(@"Add-Content -Path 'My Repo/progress.md.bak' -Value 'Task 4: complete'")]
    [Arguments(@"Add-Content -Path 'C:\My Repo\progress.md.bak' -Value 'Task 4: complete'")]
    public async Task A_PowerShell_append_to_a_backup_beside_the_ledger_is_not_a_ledger_moment(string command) {
        var evt = ClaudeTaskListEvent.Parse(Payload("PowerShell", new JsonObject { ["command"] = command }));

        await Assert.That(evt?.FromLedger).IsNotEqualTo(true);
    }

    /// The append spelling Claude's Windows shell offers besides `>>`: the file name is positional
    /// or behind `-Path`/`-FilePath`, and further parameters may sit on either side of it — a parameter
    /// before the destination does not hide it. A quoted path may hold spaces, so it is one destination
    /// rather than several parameters.
    [Test]
    [Arguments("Add-Content progress.md 'Task 4: complete'")]
    [Arguments("Add-Content -Path progress.md -Value 'Task 4: complete'")]
    [Arguments("Out-File progress.md -Append -InputObject 'Task 4: complete'")]
    [Arguments("Set-Content -Path progress.md -Value 'Task 4: complete'")]
    [Arguments("Tee-Object -FilePath progress.md -Append -InputObject 'Task 4: complete'")]
    [Arguments(@"Add-Content -Path 'C:\My Repo\progress.md' -Value 'Task 4: complete'")]
    [Arguments(@"Tee-Object -FilePath ""C:\My Repo\progress.md"" -Append -InputObject 'Task 4: complete'")]
    [Arguments("Add-Content -Value 'Task 4: complete' -Path progress.md")]
    [Arguments("Add-Content -Encoding utf8 progress.md -Value 'Task 4: complete'")]
    public async Task A_PowerShell_cmdlet_write_to_the_ledger_is_a_ledger_moment(string command) {
        var evt = ClaudeTaskListEvent.Parse(Payload("PowerShell", new JsonObject { ["command"] = command }));

        await Assert.That(evt?.Kind).IsEqualTo(ClaudeTaskListEvent.Moment.Completed);
        await Assert.That(evt?.FromLedger).IsTrue();
    }

    [Test]
    [Arguments("Bash")]
    [Arguments("PowerShell")]
    public async Task A_shell_command_that_never_names_the_ledger_is_ignored(string tool) {
        await Assert.That(ClaudeTaskListEvent.Parse(Payload(tool, new JsonObject { ["command"] = "git commit -m complete" }))).IsNull();
    }

    /// A path the command only names or reads is not written: a file name that is another parameter's
    /// value, one that merely ends in the ledger's own, or the content written into an explicit
    /// destination, is not the destination.
    [Test]
    [Arguments("Get-Content progress.md")]
    [Arguments("Add-Content notes.md 'Task 4: complete'")]
    [Arguments("Add-Content -Value progress.md")]
    [Arguments("Set-Content -Path notes.md -Value (Get-Content progress.md)")]
    [Arguments("Add-Content notprogress.md 'Task 4: complete'")]
    [Arguments("Add-Content -Path notprogress.md -Value 'Task 4: complete'")]
    [Arguments("Add-Content -Path 'notprogress.md' -Value 'Task 4: complete'")]
    [Arguments("Add-Content -Path notes.md 'progress.md'")]
    [Arguments("Add-Content -LiteralPath notes.md 'progress.md'")]
    [Arguments("Add-Content -Path notes.md -Encoding utf8 'progress.md'")]
    public async Task A_PowerShell_call_that_does_not_write_the_ledger_is_ignored(string command) {
        await Assert.That(ClaudeTaskListEvent.Parse(Payload("PowerShell", new JsonObject { ["command"] = command }))).IsNull();
    }

    /// `-WhatIf` reports the append instead of making it, so no ledger line lands and there is nothing to
    /// remind. `-WhatIf:$true` is the same switch spelled with its value.
    [Test]
    [Arguments("Add-Content -Path progress.md -Value 'Task 4: complete' -WhatIf")]
    [Arguments("Add-Content -Path progress.md 'Task 4: complete' -WhatIf:$true")]
    [Arguments("Add-Content -WhatIf -Path progress.md 'Task 4: complete'")]
    [Arguments("Set-Content -Path progress.md -Value 'Task 4: complete' -whatif")]
    public async Task A_PowerShell_WhatIf_append_is_not_a_ledger_moment(string command) {
        await Assert.That(ClaudeTaskListEvent.Parse(Payload("PowerShell", new JsonObject { ["command"] = command }))).IsNull();
    }

    /// `-WhatIf:$false` performs the write, a suppressed call on another statement of the same command
    /// line suppresses only its own, and a switch quoted as content suppresses nothing.
    [Test]
    [Arguments("Add-Content -Path progress.md -Value 'Task 4: complete' -WhatIf:$false")]
    [Arguments("Add-Content -WhatIf:$false -Path progress.md 'Task 4: complete'")]
    [Arguments("Set-Content -Path notes.md -Value 'draft' -WhatIf; Add-Content -Path progress.md 'Task 4: complete'")]
    [Arguments("Add-Content -Path progress.md -Value 'Task 4: complete -WhatIf'")]
    public async Task A_PowerShell_write_beside_a_WhatIf_still_moves_the_ledger(string command) {
        var evt = ClaudeTaskListEvent.Parse(Payload("PowerShell", new JsonObject { ["command"] = command }));

        await Assert.That(evt?.Kind).IsEqualTo(ClaudeTaskListEvent.Moment.Completed);
        await Assert.That(evt?.FromLedger).IsTrue();
    }

    /// A suppressed statement supplies no entry: only the statements that do write reach the ledger
    /// reader, so a completion reported by a `-WhatIf` line is not one.
    [Test]
    public async Task A_PowerShell_WhatIf_statement_supplies_no_ledger_entry() {
        var evt = ClaudeTaskListEvent.Parse(Payload("PowerShell", new JsonObject {
            ["command"] = "Add-Content progress.md 'Task 1: complete' -WhatIf; Add-Content progress.md 'Task 2: started'"
        }));

        await Assert.That(evt?.Kind).IsEqualTo(ClaudeTaskListEvent.Moment.Created);
        await Assert.That(evt!.Moves).IsEquivalentTo(new[] { new ClaudeTaskListEvent.TaskMove("2", PlanTaskState.InProgress) });
    }

    /// A piped append keeps the entry it pipes: the whole writing statement is read, not just the cmdlet.
    [Test]
    public async Task A_piped_PowerShell_ledger_write_supplies_its_entry() {
        var evt = ClaudeTaskListEvent.Parse(Payload("PowerShell", new JsonObject {
            ["command"] = "'Task 5: complete' | Add-Content progress.md"
        }));

        await Assert.That(evt?.Kind).IsEqualTo(ClaudeTaskListEvent.Moment.Completed);
        await Assert.That(evt!.Moves).IsEquivalentTo(new[] { new ClaudeTaskListEvent.TaskMove("5", PlanTaskState.Completed) });
    }

    /// A backtick continues the command onto the next line, so the switch that follows belongs to the
    /// write before it and suppresses it.
    [Test]
    public async Task A_backtick_continued_WhatIf_suppresses_the_ledger_write() {
        var evt = ClaudeTaskListEvent.Parse(Payload("PowerShell", new JsonObject {
            ["command"] = "Add-Content progress.md 'Task 4: complete' `\n-WhatIf"
        }));

        await Assert.That(evt).IsNull();
    }

    /// A backtick-escaped quote is content inside a double-quoted string, so the switch it hides is not
    /// the call's own and the write still happens.
    [Test]
    public async Task A_quoted_WhatIf_behind_an_escaped_quote_still_writes_the_ledger() {
        var evt = ClaudeTaskListEvent.Parse(Payload("PowerShell", new JsonObject {
            ["command"] = "Add-Content progress.md -Value \"Task 4: complete `\"-WhatIf`\"\""
        }));

        await Assert.That(evt?.Kind).IsEqualTo(ClaudeTaskListEvent.Moment.Completed);
    }

    /// A doubled quote is the escape inside a single-quoted string, so the switch after it is content.
    [Test]
    public async Task A_single_quoted_WhatIf_behind_a_doubled_quote_still_writes_the_ledger() {
        var evt = ClaudeTaskListEvent.Parse(Payload("PowerShell", new JsonObject {
            ["command"] = "Add-Content progress.md -Value 'It''s Task 4: complete -WhatIf'"
        }));

        await Assert.That(evt?.Kind).IsEqualTo(ClaudeTaskListEvent.Moment.Completed);
    }

    [Test]
    public async Task The_ledger_nudge_points_at_the_plan_the_ledger_names() {
        var nudge = new ClaudeTaskListEvent(Sid.Replace("-", ""), ClaudeTaskListEvent.Moment.Created, FromLedger: true).Nudge();

        await Assert.That(nudge).Contains("ledger's first line");
        await Assert.That(nudge).Contains("`declare_plan_document`");
    }

    [Test]
    public async Task Ledger_entries_become_task_moves() {
        var evt = ClaudeTaskListEvent.Parse(Payload("Bash", new JsonObject {
            ["command"] = "echo \"Task 1: dispatched (base 90377c69e)\" >> .superpowers/sdd/x/progress.md && echo \"Task 2: complete\" >> progress.md"
        }));

        await Assert.That(evt!.Moves).IsEquivalentTo(new[] {
            new ClaudeTaskListEvent.TaskMove("1", PlanTaskState.InProgress),
            new ClaudeTaskListEvent.TaskMove("2", PlanTaskState.Completed),
        });
    }

    [Test]
    public async Task An_implementer_dispatch_moves_its_task() {
        var dispatch = ClaudeTaskListEvent.Parse(Payload("Agent", new JsonObject { ["description"] = "Implement Task 1: Eventuous 0.17.0" }));
        var other    = ClaudeTaskListEvent.Parse(Payload("Agent", new JsonObject { ["description"] = "Find API endpoints" }));

        await Assert.That(dispatch!.Moves).IsEquivalentTo(new[] { new ClaudeTaskListEvent.TaskMove("1", PlanTaskState.InProgress) });
        await Assert.That(dispatch.Nudge()).IsNull();
        await Assert.That(other).IsNull();
    }

    [Test]
    public async Task A_plan_write_carries_the_tasks_its_result_reported() {
        var hook = JsonNode.Parse(Payload("mcp__plugin_kcap_kcap-plans__update_plan_task"))!.AsObject();
        hook["tool_response"] = new JsonArray(new JsonObject {
            ["type"] = "text",
            ["text"] = """{"plan_id":"p","task":{"task_id":"f553eb7d","ordinal":1,"title":"Task 1: Eventuous","status":"in_progress"}}"""
        });

        var evt = ClaudeTaskListEvent.Parse(hook.ToJsonString());

        await Assert.That(evt!.Kind).IsEqualTo(ClaudeTaskListEvent.Moment.PlanWritten);
        await Assert.That(evt.PlanTasksAreWhole).IsFalse();
        await Assert.That(evt.PlanTasks).IsEquivalentTo(new[] { new PlanTaskState("f553eb7d", 1, "Task 1: Eventuous", "in_progress") });
    }

    [Test]
    public async Task Only_moves_the_plan_has_not_caught_up_with_lag() {
        var plan = new[] {
            new PlanTaskState("a1", 1, "Task 1: one", "pending"),
            new PlanTaskState("b2", 2, "Task 2: two", "in_progress"),
            new PlanTaskState("c3", 3, null, "pending"),
        };
        var evt = new ClaudeTaskListEvent(Sid.Replace("-", ""), ClaudeTaskListEvent.Moment.Created, FromLedger: true) {
            Moves = [new("1", PlanTaskState.InProgress), new("2", PlanTaskState.InProgress), new("3", PlanTaskState.Completed), new("9", PlanTaskState.Completed)]
        };

        var lagging = evt.Lagging(plan);

        await Assert.That(lagging.Select(l => l.Task.TaskId)).IsEquivalentTo(new[] { "a1", "c3" });
        await Assert.That(ClaudeTaskListEvent.PairingNudge(lagging)).Contains("`task_id` `a1` and `status` `in_progress`");
    }

    [Test]
    public async Task The_nudge_names_the_tools_and_the_session() {
        var nudge = new ClaudeTaskListEvent(Sid.Replace("-", ""), ClaudeTaskListEvent.Moment.Created, FromLedger: true).Nudge();

        await Assert.That(nudge).Contains("`set_plan_tasks`");
        await Assert.That(nudge).Contains("`update_plan_task`");
        await Assert.That(nudge).Contains(Sid.Replace("-", ""));
    }

    [Test]
    public async Task A_session_id_that_is_not_a_guid_suppresses_the_nudge() {
        await Assert.That(new ClaudeTaskListEvent("ab`cd", ClaudeTaskListEvent.Moment.Created, FromLedger: true).Nudge()).IsNull();
    }
}
