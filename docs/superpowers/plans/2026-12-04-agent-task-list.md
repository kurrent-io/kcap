# Claude Desktop Task List Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Show Claude Desktop's task list above the desktop composer, keep it out of kcap plans, and remove the old harness task list support.

**Architecture:** `Capacitor.Cli.Core` folds Claude Desktop's list tool calls into a list. The desktop chat feeds it from transcript envelopes, the way `WakeUpActivity` does, and a composer-tray card presents it with `PlanTaskRow` and the plan's marks.

**Tech Stack:** .NET 11 (NativeAOT), Avalonia, ReactiveUI, TUnit.

**Spec:** `docs/superpowers/specs/2026-12-04-agent-task-list-design.md`

## Global Constraints

- No server, protocol or local-IPC change.
- Claude Desktop's tool names live under `src/Capacitor.Cli.Core/Harness/Claude/`.
- Parse JSON with `JsonElementExtensions` / `JsonNode`, no reflection serialization.
- One type per file, except an enum with its extensions or a small closed record hierarchy.
- Comments only for a trap or constraint, per `AGENTS.md`.
- Commit subjects at most 80 characters, no invented issue reference.
- Instruction text, verbatim: `A kcap plan is for mid- to long-horizon work: a spec or plan whose tasks take hours or span sessions. Don't record the short list of what you're doing in the next few minutes.`

## Review Focus

- A position update whose base list is in history not yet loaded: no card, no throw (Task 2).
- A list call that failed or was refused: the list does not change (Task 3).
- Positions outside the list (`done: [9]`, `start: 0`): ignored (Task 2).
- Malformed or truncated input JSON: ignored (Task 2).
- Switching sessions or a feed reset: no rows carried over (Task 3).

**Input shapes:** `items` and `done`/`start` were seen in a real transcript; `advance` and `wrap_up` come from the tools' own descriptions. Check those two in a live Claude Desktop session before the PR.

---

### Task 1: Remove the old task list support and reword the plan guidance

**Files:**
- Modify: `src/Capacitor.Cli/Commands/McpPlansServer.cs:44-49` (`ServerInstructions`)
- Modify: `src/Capacitor.Cli/PlansNudgeEmitter.cs` (`Build`)
- Modify: `kcap/skills/plans/SKILL.md` (the "replace the harness's task list" sentence)
- Modify: `src/Capacitor.Cli/Harness/Claude/ClaudeTaskListEvent.cs`
- Modify: `kcap/hooks/hooks.json:89`, `kcap/hooks/hooks.windows.json:96`
- Modify: `src/Capacitor.App/ViewModels/ToolSummary.cs:27` (drop the `TodoWrite` and `update_plan` entries)
- Test: `test/Capacitor.App.Tests.Unit/ViewModels/ToolSummaryTests.cs`, `test/Capacitor.Cli.Tests.Unit/Harness/Claude/ClaudeTaskListEventTests.cs`, `test/Capacitor.Cli.Tests.Unit/Commands/Harness/ClaudeHookCommandTests.cs`

**Interfaces:**
- Produces: `ClaudeTaskListEvent.Parse` returns null for `TaskCreate`, `TaskUpdate` and `TodoWrite`.

- [ ] **Step 1: Failing test**

```csharp
[Test]
[Arguments("TaskCreate")]
[Arguments("TaskUpdate")]
[Arguments("TodoWrite")]
public async Task The_harness_task_list_is_not_a_plan_moment(string tool) {
    await Assert.That(ClaudeTaskListEvent.Parse(Payload(tool, new JsonObject { ["status"] = "completed" }))).IsNull();
}
```

Delete the tests that expect a moment from these tools; move the once-per-session tests in `ClaudeHookCommandTests` to a `progress.md` ledger write payload.

- [ ] **Step 2:** `dotnet run --project test/Capacitor.Cli.Tests.Unit/Capacitor.Cli.Tests.Unit.csproj -- --treenode-filter "/*/*/ClaudeTaskListEventTests/*"` → the new test FAILS.
- [ ] **Step 3:** Remove the native-tool arm of `Parse`, `AnyCompleted`, and the nudge openings only that arm could reach. Drop `TaskCreate|TaskUpdate|TodoWrite|` from both hook matchers. Keep the `--task-list` flag: installed hook files pass it. Remove the two `ToolSummary` entries and their row in `ToolSummaryTests`.
- [ ] **Step 4:** Put the verbatim instruction text in `ServerInstructions` (replacing the "Keep whatever ledger…" sentence's second half, keeping "Keep whatever ledger your own workflow asks for as well."), in `PlansNudgeEmitter.Build`, and in the skill.
- [ ] **Step 5:** Run both test classes → PASS.
- [ ] **Step 6:** Run `ToolSummaryTests` → PASS. Commit `Remove harness task list support and scope plans to longer work`.

### Task 2: Fold Claude Desktop's list calls

**Files:**
- Create: `src/Capacitor.Cli.Core/Harness/Claude/ClaudeDesktopTaskList.cs`, `ClaudeDesktopTask.cs`, `ClaudeDesktopTaskState.cs`
- Test: `test/Capacitor.Cli.Core.Tests.Unit/Harness/Claude/ClaudeDesktopTaskListTests.cs`

**Interfaces:**
- Produces (namespace `Capacitor.Cli.Core.Harness.Claude`):
  - `enum ClaudeDesktopTaskState { Pending, InProgress, Completed }`
  - `record ClaudeDesktopTask(string Title, ClaudeDesktopTaskState State)`
  - `ClaudeDesktopTaskList.IsListTool(string? toolName) : bool`
  - `ClaudeDesktopTaskList.Apply(IReadOnlyList<ClaudeDesktopTask> tasks, string toolName, string? inputJson) : IReadOnlyList<ClaudeDesktopTask>`, returning `tasks` itself when the call changes nothing

| Tool | Input | Effect |
|---|---|---|
| `mcp__ccd_turn__update_plan` | `{items:[{content,status}]}` | replaces the list; wins over the other keys |
| | `{advance:true}` | completes the in-progress step, starts the next pending one |
| | `{done:[1,2], start:4}` (1-based) | completes `done`, then starts `start` |
| `mcp__ccd_turn__wrap_up` | any | completes every step |

Statuses are `pending`, `in_progress`, `completed`; anything else reads as pending.

- [ ] **Step 1: Failing tests** (`Fold` applies `(tool, input)` calls in order; `States` joins each state's initial `P`/`I`/`C`)

```csharp
const string Update = "mcp__ccd_turn__update_plan";
const string Three = """{"items":[{"content":"a","status":"in_progress"},{"content":"b","status":"pending"},{"content":"c","status":"pending"}]}""";

[Test] public async Task Items_replace_the_list() =>
    await Assert.That(States(Fold((Update, Three)))).IsEqualTo("IPP");

[Test] public async Task Advance_completes_the_current_step_and_starts_the_next() =>
    await Assert.That(States(Fold((Update, Three), (Update, """{"advance":true}""")))).IsEqualTo("CIP");

[Test] public async Task Done_and_start_are_one_based_positions() =>
    await Assert.That(States(Fold((Update, Three), (Update, """{"done":[1,2],"start":3}""")))).IsEqualTo("CCI");

[Test] public async Task Positions_outside_the_list_are_ignored() =>
    await Assert.That(States(Fold((Update, Three), (Update, """{"done":[9],"start":0}""")))).IsEqualTo("IPP");

[Test] public async Task Wrap_up_completes_the_list() =>
    await Assert.That(States(Fold((Update, Three), ("mcp__ccd_turn__wrap_up", "{}")))).IsEqualTo("CCC");

[Test] public async Task A_position_update_with_no_list_leaves_it_empty() =>
    await Assert.That(Fold((Update, """{"advance":true}"""))).IsEmpty();

[Test] public async Task Unreadable_input_changes_nothing() =>
    await Assert.That(States(Fold((Update, Three), (Update, "{\"items\":")))).IsEqualTo("IPP");
```

- [ ] **Step 2:** `dotnet run --project test/Capacitor.Cli.Core.Tests.Unit/Capacitor.Cli.Core.Tests.Unit.csproj -- --treenode-filter "/*/*/ClaudeDesktopTaskListTests/*"` → FAILS to compile.
- [ ] **Step 3:** Implement `Apply`.
- [ ] **Step 4:** Same command → PASS.
- [ ] **Step 5:** Commit `Read Claude Desktop's task list from its tool calls`.

### Task 3: Track and present the list

**Files:**
- Create: `src/Capacitor.App/ViewModels/AgentTaskActivity.cs`, `AgentTaskCardViewModel.cs`
- Modify: `src/Capacitor.App/ViewModels/ChatTabViewModel.cs` (beside each `_wakeUpActivity` / `NoteWakeUpCalls` / `_planActivity` site: feed switch ~1718, session info ~1533, reset ~2216, `InsertOlder` ~2402, `Finish` ~2444)
- Test: `test/Capacitor.App.Tests.Unit/ViewModels/AgentTaskActivityTests.cs`, `AgentTaskCardViewModelTests.cs`

**Interfaces:**
- Consumes: Task 2's `ClaudeDesktopTaskList`, `ClaudeDesktopTask`, `ClaudeDesktopTaskState`.
- Produces:
  - `AgentTaskActivity`: `Apply(IEnumerable<ChatProjectionResult>) : bool`, `Prepend(IEnumerable<ChatProjectionResult>) : bool`, `Items : IReadOnlyList<ClaudeDesktopTask>`, `Clear()`. `bool` means `Items` changed. Calls keep transcript order; a change applies only after a successful result.
  - `AgentTaskCardViewModel`: `Show(IReadOnlyList<ClaudeDesktopTask>)`, `bool SessionOver`, `Rows : IAvaloniaReadOnlyList<PlanTaskRow>`, `HasRows`, `HeaderText`, `CurrentState : Capacitor.Client.PlanTaskState`, `IsExpanded`, `ToggleCommand`, `AccessibleName`
  - `ChatTabViewModel.AgentTasks : AgentTaskCardViewModel`

- [ ] **Step 1: Failing tests**, built like `WakeUpActivityTests`:
  - `A_call_counts_once_its_result_arrives`: call only → `Items` empty; after result → 3 items.
  - `A_failed_call_changes_nothing`: result with `ToolIsError` → unchanged, returns false.
  - `Older_history_is_applied_before_what_is_already_there`: `Apply` an `advance`, then `Prepend` the 3-item list → states `CIP`.
  - `Clear_drops_the_list`.
  - Card: `HeaderText` is `"Tasks 1/3 · b"` for `CIP`; with nothing in progress the title is the first pending one.
  - Card: `HasRows` is false when every item is completed, and `IsExpanded` resets to false.
  - Card: rows keep their instance across `Show` calls with the same positions.
  - Card: `SessionOver` makes the in-progress row `IsStarted`, not `IsActive`.
  - `AccessibleName` is `"Tasks, 1 of 3 done, current: b, collapsed"`.
- [ ] **Step 2:** `dotnet run --project test/Capacitor.App.Tests.Unit/Capacitor.App.Tests.Unit.csproj -- --treenode-filter "/*/*/AgentTask*/*"` → FAILS to compile. Run App tests with `env -u` for any exported `KCAP_*`.
- [ ] **Step 3:** Implement; a row's id is its position; sync rows with `StableRows.Sync` and present them through `PlanTaskRow.Present(new PlanBoardTask(...), sessionOver)`.
- [ ] **Step 4:** Same command → PASS.
- [ ] **Step 5:** Commit `Track the agent's task list in the chat view model`.

### Task 4: The card above the composer

**Files:**
- Create: `src/Capacitor.App/Design/PlanMarks.axaml` (the `PlanMark` template and the row mark with its pulse, moved from `WorkContextView.axaml:242-274`)
- Modify: `src/Capacitor.App/App.axaml` (merge it), `Views/WorkContextView.axaml` (use it), `Views/ChatTabView.axaml` (card in the composer tray stack, after `WakeUpsBanner`)
- Test: `test/Capacitor.App.Tests.Unit/ViewModels/ChatTabViewModelTests.AgentTasks.cs`

**Interfaces:**
- Consumes: `ChatTabViewModel.AgentTasks`.

- [ ] **Step 1: Failing test**, built like `ChatTabViewModelTests.WakeUpStrip.cs`: a transcript with a Desktop list call and its result shows `AgentTasks.HasRows` with 3 rows; appending `wrap_up` and its result hides it; a feed reset leaves no rows.
- [ ] **Step 2:** Run with `--treenode-filter "/*/*/ChatTabViewModelTests/Agent*"` → FAILS.
- [ ] **Step 3:** Move the marks, add the card with the wake-up banner's structure (`composerTrayCard`, backdrop, `kcapGhost tasksToggle`, chevrons, `MaxHeight="144"` scroll). Names: `AgentTasksCard`, `AgentTasksToggle`. Fix any wiring the test shows missing.
- [ ] **Step 4:** Test PASSES; then the whole App suite passes.
- [ ] **Step 5:** Look at it running (folded, open, ended session; light and dark).
- [ ] **Step 6:** `dotnet publish src/Capacitor.Cli/Capacitor.Cli.csproj -c Release 2>&1 | grep -E 'IL[23][01][0-9]{2}'` → no output. `bash scripts/check-duplication.sh` → passes.
- [ ] **Step 7:** Commit `Show the agent's task list above the composer`.
