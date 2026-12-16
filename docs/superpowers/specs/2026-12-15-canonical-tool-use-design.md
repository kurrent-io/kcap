# Canonical tool use

**Consolidated draft for [AI-4410](https://linear.app/kurrent/issue/AI-4410) · 15 December 2026**

[Local recording and replication](2026-12-15-local-session-history-design.md) · [Example event histories](canonical-tool-use.examples.json) · [Glossary](../../../CONTEXT.md) · [Existing ingress](2026-11-16-canonical-transcript-ingress-design.md)

A reader should see the same file and range for Claude `Read`, OpenCode `read` and a literal shell read. They should also see the exact command the agent asked the harness to run. A read label must never hide a possible write.

Normalise each invocation and each result on the recording client. Preserve the original capture-approved arguments, output, name, IDs and timing. The shared Protobuf messages describe the request, the harness's observations and the final result. One shared reader joins them into a tool use and one presenter formats it for desktop, web and mobile. The join never blocks recording, replication, accounting or an approval.

**Contract authority.** The companion `kurrent-io/kurrent-agents` draft (`55da635`, schema v2, packages 0.6.0) owns the wire types in `schema/proto/kurrent/agent/v2/{value_types,events,usage}.proto`. Its `schema/SCHEMA_v2.md` defines semantics in sections 3.3, 3.4, 3.6 and 5.4. This document defines kcap's mapping and presentation. The local history design owns durability, identity, the control path and rollout. All three are registered with the work item. The CLI still references package 0.5.0. These are adoption requirements.

## What a reader sees

| Recorded request | Example row | What expansion adds |
|---|---|---|
| Claude `Read(file_path="a.cs")` or OpenCode `read(filePath="a.cs")` | Read **a.cs** | Range if known, recorded contents |
| Codex `exec_command` or Claude `Bash` with `cat a.cs` | Read **a.cs** · shell | Exact command, exit code if reported, output |
| `cat a.cs \| tee copy` | Ran a command · shell | Show both requested targets when fully understood. Always show the full pipeline. |
| A script with a conditional read and two MCP calls | Ran JavaScript | Script and outer result. Separate observed calls from static hints |
| `Skill("review")` | Requested skill **review** | Arguments, response and separate delivery evidence |
| `cat skills/review/SKILL.md` | Read **skills/review/SKILL.md** · shell | Separate inferred load only with matching delivery evidence |
| MCP `issues.get_issue` | Called **issues.get_issue** | Named server and tool, arguments and response |
| `WebSearch` or a Codex search action | Searched the web for **acp tool kinds** | Reported hits if any. A status alone supplies none |
| `WebFetch` or a Codex `openPage` action with a URL | Fetched **example.org/docs** | Recorded URL and returned content |
| Patch requesting changes to two files, explicitly rejected | Edit denied · **2 files requested** | Proposed patch and reason. No files counted as changed |

A running call says “Reading a.cs”. A failed one says “Read failed · a.cs”. A result with no success signal says “Read a.cs · outcome unknown”. The same presenter owns these distinctions everywhere. Tight layouts can omit optional detail.

## What exists

The CLI and server share broad categories. Readers still reconstruct the meaning downstream. These observations describe the existing adapters before adoption of the shared changes.

* [TranscriptProjection](../../../src/Capacitor.Models.Transcripts/TranscriptProjection.cs) builds `AssistantToolCallsGenerated` with one or more `ToolCallInfo` values and `ToolResultReceived` with a `call_id`. Several adapters map web search and fetch to the same [ACP kind](../../../src/Capacitor.Models.Transcripts/AcpToolKind.cs). Claude keeps `Bash` as `execute`, while Codex refines some commands. Changing those classifications would change existing consumers.
* [TranscriptEnvelopes.From](../../../src/Capacitor.Cli.Core/TranscriptEnvelopes.cs) passes the name and arguments to desktop chat, omits the kind and error evidence on this path, and caps result text at 4,096 UTF-16 units. [ToolSummary](../../../src/Capacitor.App/ViewModels/ToolSummary.cs), [ToolDetail](../../../src/Capacitor.App/ViewModels/ToolDetail.cs), `ToolInspection` and `ToolCards` recover details. A name-based table cannot distinguish a Codex web search from opening a page.
* On the server, `ToolCallPair` and `SessionToolCallMapping` read the first call. `ToolInputViewMapping`, `ToolResultViewMapping`, `ChatToolTarget`, the web timeline and mobile `ToolLabels` each make display decisions. Mobile’s expanded response has a separate 16,000-unit cap. Sending a category alone leaves the duplicate work in place.
* [CanonicalVendors](../../../src/Capacitor.Cli.Core/Transcripts/CanonicalVendors.cs) enables Claude, OpenCode and Codex when the server supports canonical batches. Other transcript producers, hosted journal frames and old clients still need a path. Server Core already references `Capacitor.Models.Transcripts` through `src/cli`.

## Wire contract

Use the generated types directly. One `AssistantToolCallsGenerated` can contain several independent `tool_calls`. A single `ToolCallInfo` can itself describe several ordered operations. Preserve both orders. Two calls have independent IDs and results. Two operations in one invocation share a call ID and overall outcome.

For example, this is one element of `tool_calls`. The command requests two operations. Any approval covers the command as a whole. Its result can be missing or report partial success.

```json
{
  "call_id": "c7",
  "tool_name": "Bash",
  "arguments": { "command": "cat a.cs | tee copy" },
  "tool_kind": "execute",
  "invocation": {
    "via": "shell",
    "inputs": [{ "role": "command", "argument_pointer": "/command" }]
  },
  "operations": [
    { "tool_kind": "read", "file_read": { "path": "a.cs" } },
    { "tool_kind": "edit", "file_change": { "op": "write", "path": "copy" } }
  ]
}
```

The [examples](canonical-tool-use.examples.json) contain independent scenarios. Each `events` list shows observations in arrival order. `source`, `id`, `type` and `expect` are fixture labels. Only `payload` goes through the named Protobuf message. These synthetic examples combine edge cases to exercise the reader. Actual projections preserve each vendor’s call grouping, timestamps and ID derivations. No scenario wrapper goes on the wire.

The companion schema repository pairs selected client inputs with proposed payloads in `schema/fixtures/histories/`. Run `python3 schema/fixtures/verify_client_inputs.py /path/to/kcap` from that repository when refreshing them. Review changed inputs and expected mappings together. Preserve the original format-1 expectations in the client suite.

| Client source | What the shared reader should show |
| --- | --- |
| [Claude transcript](../../../test/Capacitor.Models.Transcripts.Tests.Unit/Harness/Claude/Fixtures/claude-parity.jsonl) | Equal counters alone cannot identify an echo. Lines 1 and 2 contribute 40 tokens in the schema excerpt. Line 5 adds 20 for a full replay total of 60. Exclude line 9 with its invalid UUID. Keep the unmatched failure separate from the successful call. |
| [Codex rollout](../../../test/Capacitor.Models.Transcripts.Tests.Unit/Harness/Codex/Fixtures/codex-parity.jsonl) | A search with a synthetic status and no invented hits. A later patch report amends the result by ID. |
| [OpenCode write and shell read](../../../test/Capacitor.Models.Transcripts.Tests.Unit/Harness/OpenCode/Fixtures/v2-tool-turn.jsonl) and [native error](../../../test/Capacitor.Models.Transcripts.Tests.Unit/Harness/OpenCode/Fixtures/v2-shell-and-error.jsonl) | A shell read and native read have the same kind. Only the missing-file read fails. |
| [Kiro tool results](../../../test/Capacitor.Models.Transcripts.Tests.Unit/Harness/Kiro/Fixtures/kiro-turns.jsonl) | Resolve only the matching call. Preserve an unmatched failure and an unknown outcome independently. |
| [Antigravity resume](../../../test/Capacitor.Cli.Daemon.Tests.Unit/Harness/Antigravity/Engine/Fixtures/resume-trajectory.json) and [next snapshot](../../../test/Capacitor.Cli.Daemon.Tests.Unit/Harness/Antigravity/Engine/Fixtures/resume-snapshot.jsonl) | Distinguish the repeated prefix from a new response with identical text. |

### Mapping the extension proposal

Use the shared fields for new writes. The earlier `extensions.kcap_tool` schema described an experiment. Do not emit parallel representations or assume that existing data contains that block. When reading an experimental recording, accept only validated, unambiguous fallback evidence and never shift a missing slot to another call.

| Earlier proposal | Shared representation and reader behaviour |
|---|---|
| Parallel `calls[i]` block | Use the `ToolCallInfo` itself. An unmapped call keeps its own slot, ID, name and arguments. |
| `via`, `actor`, `language`, MCP identity | `invocation` on the call. Include the known working directory. A later endpoint may arrive on `details.mcp`. |
| Single `action` | `operations[]`, each with an ACP `tool_kind` and at most one typed target. The outer kind summarises the whole request. |
| `input[].arg` path segments | `invocation.inputs[]` with `role` and `argument_pointer` into this call's arguments. An optional zero-based `operation_index` ties the input to a particular operation. |
| `terminal: false` | `ToolProgressReported`. A final `ToolResultReceived` settles the call. A later `ToolResultAmended` targets the original result event ID. |
| `outcome`, `origin`, result body | Canonical fields on `ToolResultReceived`. `origin` distinguishes reported from synthetic. A synthetic status supplies no output by itself. |
| Counts, exit, duration and truncation | `details.lines`, `matches`, `exit_code`, `duration_ms` and `output_truncated`. Absent numbers mean unknown. Preserve zero. |
| Requested and applied `changes` | Each request uses `operations[].file_change`. The response lists only reported effects in `details.applied_changes.items`. An absent wrapper means unknown. `{}` means explicitly none. |
| `partial` | `invocation.partial` or `details.partial` marks omitted facts. Keep capture truncation separate from transport and presentation cuts. |
| Hints and previews | Derived by the shared reader from permitted data. Preserve unique native evidence in the owning vendor's extension if the base payload cannot express it. Hints have no independent identity, effects or usage. |

For a producer-specific deviation on one call use that call's `extensions.<slug>`. Reserve event extensions for evidence about the event. Never populate the server-owned `capacitor` or `capacitor_turn` blocks on the client.

### Inputs and output

Start with operations, endpoints, result details and the original arguments. `inputs[]` is optional. Initially emit only known command or code references where the presenter needs the original text. Defer indexed edit pairs until the Pi diff case shows a benefit. Existing readers must accept those pairs. No caller needs to index arbitrary JSON or generate references for every argument.

A JSON Pointer follows literal keys and array indices within the visible argument object. Escape a key's `~` and `/` as `~0` and `~1`. For example, `/edits/0/oldText` can supply a before value for operation zero. Omitting the operation index refers to the full invocation. Reject an invalid index, malformed pointer or unsupported value type. Allow strings and, for commands, arrays of strings with their argv boundaries intact. A broken reference falls back to generic input. A shell interpretation requires a usable original command.

Keep the recorded result string as the primary body. Offer bounded, ordered previews of stderr, patches, JSON or MCP text where the source supports them. Distinguish absent, empty, redacted and truncated output. Preserve the authorised original for inspection. Never duplicate a script, image or patch into every summary.

### One tool use in memory

The join produces this read model for both server and desktop. Each half combines the existing envelope with its decoded facts. Consumers can use this model without decoding native arguments. A separate inspection request can still retrieve the authorized original.

```text
ToolUse
  key          session, agent stream, call event id, slot
  call         call id, recorded name, ACP kind, time, actor, via, ordered operations, inputs, hints
  progress?    latest nonterminal observation
  result?      result event id, time, outcome, origin, output, previews, measurements, changes
  state        pending | answered | missing | unavailable
```

The pipeline produces one row. Show both requested operations and the original command. Even if the command fails, the result can report that `copy` was written. Count one invocation, two requested operations, and only the file changes the harness confirmed. A repeated change to the same path can count as another operation without increasing the number of distinct files.

### Identity and time

Key the row by the existing session and agent stream, call event id and zero-based slot. Use the producer’s stable sequence plus slot for a local journal until the event identity is available. Use a nonempty call ID within that source and active ancestry for correlation. Deduplicate event ids before pairing. Reconcile an ephemeral update by its existing item id.

In stream order, attach a result to the single unanswered matching call. Retain out-of-order halves until the ordered history is available. A reused id after settlement starts another occurrence. If ids collide among open calls, are absent or leave an orphan, preserve the separate records with unresolved status. Never guess from nearby text, tools, timing or a dispatch. A bounded page can ask for the other half using the row key. A closed page alone cannot prove the session ended.

An unanswered live call is pending. Progress can update the row but cannot supersede a terminal result. A final response with insufficient evidence settles as `unknown`. An ended session without a final response shows “No final result recorded”. A result outside the loaded slice shows “Result unavailable”. None implies success. Resolve late results and amendments onto the original row. Arrival order is insufficient to choose between two possible targets.

**Independent control and usage.** The authenticated live handler can append `InterruptIssued` and `InterruptResolved` to the root session before the call reaches the server. Mirror nested decisions to the originating subsession. Independently recorded workers retain their own root when linked later. Keep the decision and responder auditable in the owning root even after runtime records disappear. Use request identity for the pair and explicit call references for the overlay. `call_index` selects a call slot in `call_event_id`. `operation_index` selects an operation inside a call. Keep both separate from the dispatch stamp. Replaying a linked approval neither executes the request nor proves execution. Transcript-only evidence cannot settle a live prompt.

`UsageApplied` names assistant event IDs. An assistant event with twelve tool calls is still one target. Charge once per source and attribution ID, with exactly one non-echo target. The anchor may be an echo. Preserve unresolved references and avoid counting legacy inline usage or backfills for the same charge. Calls can be committed immediately even when later evidence determines the answer, cost or duration.

### Parent sessions and replay

Keep the recording stream in the row key even when the UI later nests the session under a parent. The recorder can learn the parent after both sessions already contain events. Even when one replication stream carries several agents, preserve each event's original session and logical source. A late link changes where the row appears. It cannot identify the spawning tool call or supply its result. A parent and child can both have a `call_1`.

* **Antigravity** can record a spawn as `GENERIC`. A `run_workflow` call can start several workers. Use the existing [conversation lineage](../../../src/Capacitor.Cli.Core/Harness/Antigravity/AntigravityLineage.cs) and older `INVOKE_SUBAGENT` links. A worker’s tool results belong to the worker. Keep the workflow’s own answer separate.
* **Cursor** can record a live child as a session of its own, then [link it to its parent](../../../src/Capacitor.Cli.Recording/SubagentParentLink.cs). Import can instead read [a nested transcript](../../../src/Capacitor.Cli.Core/Harness/Cursor/CursorSubagentTranscript.cs) under the parent with a child `agent_id`. Respect each route’s existing event scope. Never merge rows across streams by tool name, call id or rendered text. A trailing turn-end line can emit zero events. The import ledger owns resume progress independently of the last tool row.
* **Kiro Crew** can identify the spawning chat through `parent_session_key`. The [Crew resolver](../../../src/Capacitor.Cli.Core/Harness/Kiro/KiroCrewParentResolver.cs) maps that chat to the relevant session. Keep chat keys and parent associations out of the tool payload.

## Normalisation rules

Each harness adapter owns names, argument spellings, result conventions and synthetic records. Reuse the existing projection while structure is still available. Common code owns operation types, command interpretation and presentation. No additional reader of a vendor transcript is needed.

| Canonical target | Required evidence and limits |
|---|---|
| `read` with `file_read` | One literal path per operation. Convert known line offsets to one-based `first_line` and line counts to `limit`. Omit byte offsets and unknown units. Preserve the recorded path. |
| `edit`, `delete` or `move` with `file_change` | Concrete targets from a write, edit or parsed patch. Keep `write`, `create`, `edit`, `delete` and `move` distinct. Preserve both ends of a move. Use input references for before/after text, content or patch. |
| `search` with `file_search` or `file_list` | `rg foo src` searches content. `rg --files` lists paths. Only a content search carries a query. Leave an unknown scope absent. |
| `other` with `skill_name` | A native request. Count delivery via `SkillLoaded`. |
| `other` with `agent` | Claude Task or Agent, Codex spawn, message, wait or list and Antigravity subagent actions. Preserve requested action and known target IDs. A spawn request cannot establish lineage. |
| `other` with `plan_update` | Map TodoWrite and update_plan to replacement when complete. Use create or update for TaskCreate and TaskUpdate with a known task ID when available. |
| `read` with `media_path` | A media view request such as view_image with a recorded path. |
| `other` with `user_question` | AskUserQuestion or request_user_input_async. Keep question count and normal tool result. Acknowledgement alone supplies no answer. |
| `invocation.mcp` | Use an explicit server and tool or a known qualified name. Preserve the spelling. A known endpoint may also have a specific operation. Keep an opaque MCP invocation as `other`. Never split ambiguous underscores or treat an arbitrary query as web search. |
| `search` with `tool_search_query` or `web_search_query` | Distinguish discovery from web search using the actual operation. Inspect the Codex `web_search_call` action type. |
| `fetch` with `web_fetch_url` | Require a recorded URL to populate the target. A page reference alone cannot supply it. Synthetic completion reports status only. |
| `execute` | Preserve the command or script, mechanism and language. Use `inputs` to identify source text. Keep a partially understood shell command as `execute`. |
| `think` or `switch_mode` | Require explicit harness evidence. Use `target_mode` when reported. Reasoning text remains a separate event. |

Preserve absence when the classifier has no answer. `other` is a deliberate classification outside the vocabulary. An unfamiliar call remains visible by recorded name. ACP titles are display text and cannot identify a built-in tool by themselves.

For watched or imported questions, create historical `InterruptIssued` and `InterruptResolved` only for actually observed requests and answers with stable correlation. Use the same request ID as the live lane when proven. The presenter shows one linked interaction. Keep missing responder evidence explicit and never send a replayed prompt to a live client.

### What counts as a skill load

The recorder adds no agent tools, prompts or model calls. It records evidence that instructions reached the agent. Evaluations measure whether they were followed and helped. Use the two schema events in the owning session or child stream.

1. At discovery, and when the set changes, emit a compact `SkillsAvailable` snapshot per evidence basis. Join [ledger entries](../../../src/Capacitor.Cli.Core/Skills/SkillsLedger.cs) to the [managed identity](../../../src/Capacitor.Cli.Core/Skills/SkillDocument.cs) in the right account, repository, worktree, scope and harness. Keep name, document ID, slug, known version and content hash. Keep local paths and bodies out of the snapshot. Deduplicate installed aliases of the same version. Distinguish shadowed versions.
2. A verified file on disk supports `materialized`. A harness catalogue supports `discoverable`. A turn-specific offer supports `offered`. The [discovery probes](../../probes/2026-09-16-skills-discovery/findings.md) show why a SessionStart write can miss turn one. Never promote a file receipt to a visible offer. A new launch invalidates old visibility. Record a partial snapshot on lost coverage. Only an observed complete empty catalogue means none available.
3. Emit `SkillLoaded` against the source observation. Reference the call event and slot if present, the delivery event or stable native record, the turn when known and the applicable snapshot. Keep native requests and responses in history. A denied or failed attempt remains a tool outcome. A typed injection needs no synthetic call. Do not reconstruct versions from publication time or a later checkout.
4. Attribute once per session, agent, turn and version. Use stable source IDs for retries. Multiple distinct attempts remain visible. Prefer confirmed delivery over inferred reads when aggregating. For legacy records use a labelled fallback only where coverage is absent. Never add calls, injections and reads as separate activations of one version on the same turn.

| Observation | Evidence to retain |
|---|---|
| Claude `Skill`, Copilot or OpenCode `skill`, Gemini `activate_skill` | Inspect every call slot. Record a request in `skill_name`. Confirm `native` only if success means instruction delivery under that adapter's contract. |
| Codex rollout | Treat `internal_chat_message_metadata_passthrough.content_item_kinds` containing `skills.selected_skill_instructions` as version-specific evidence. Validate the corresponding content index, typed provenance and skill identity before recording `injected`. Compare the [injection and pasted text](../../../test/Capacitor.Models.Transcripts.Tests.Unit/Harness/Codex/Fixtures/codex-skill-injection.jsonl) with identical markup. Ignore user-pasted markup and unknown shapes. |
| Hosted Codex | A completed item alone lacks that injection metadata. Reconcile a permitted rollout side channel by stable thread, turn and record identity. Mark injection coverage unknown if absent. An optional `codex.skill_invocation` report can corroborate a read. In a local probe it missed `rtk cat` and reported a failed read, so it cannot prove delivery alone. |
| Codex, Pi, Kiro, Cursor and other file-based paths | Record a matched, delivered read as `file_read` with `inferred` confidence. A read for proofreading is possible. A name or slash command alone proves no delivery. |
| Scoped skills and automatic attachments | An observed injection with skill identity counts even without a call. A matching Claude path glob or Cursor rule alone proves nothing. Keep an attached rule such as a generic `.mdc` in vendor evidence unless it identifies a skill. |

**Independent read evidence.** Reuse the shell tokenizer on the recorded argv and working directory. Extract literal file operands per segment, even when the entire command cannot be promoted. Resolve symlinks and aliases against the capture-time ledger and verified file identity. Require a path boundary and a unique match. Reject stale content, traversal outside a registered target, a different worktree or a guessed basename. Avoid arbitrary file reads during replay.

For `rtk cat RTK.md skills/review/SKILL.md && rtk git status`, retain the command as execution. Require evidence that the particular file's instructions reached the output, such as attributable successful segment output matched locally under the capture policy. A final zero exit code, a skipped branch, `echo`, a filename match, a failed read or truncated output containing only a header cannot establish delivery. Combine observed `head`, `tail` and literal `sed -n` ranges by skill version and turn. Merge overlapping intervals. Retain partial evidence privately until delivery can be established. Never assemble different versions or turns, persist raw instructions or infer execution from a static hint.

**The denominator.** Report distinct observable sessions and turns by harness and managed version. For example, if 20 turns have a complete offer, eight include this version and three of those have confirmed loads, report 3/8 activation with the 20-turn coverage base. Show inferred-only observations and missing coverage separately. Compute discoverability rates separately. Restrict the numerator to the same cohort. Independently label relevant opportunities and evaluate outcomes on that subset. A rarely needed recovery skill can still be valuable.

### MCP identity and results

Keep each raw alias. Assign `server_key` only from a known installation or configured binding in a versioned catalogue. Thus `plugin_kcap_kcap-plans`, `kcap_plans`, `kcap-plans` and a local alias can all group under `kcap-plans` when verified. Never group solely by spelling. Ambiguous names stay opaque. Preserve a qualified name as `name_parsed` and a structured endpoint as `harness_reported`. A conflict with late Pi identity stays visible. Neither recorded provenance nor `read_only_hint` can satisfy live auto-approval. Claude must still supply its trusted hook `mcp_server` and pass the existing permission checks.

A verified filesystem endpoint can supply a generic read. Resolve work items, pages, plans and memories in kcap's presenter and server projectors by bound endpoint. Keep domain-specific targets out of the shared schema. Map Antigravity `read_resource(ServerName, Uri)` to `resources/read` with `resource_uri`. Lists and prompt methods retain their protocol method and prompt name when applicable. A tool named `read_resource` on an arbitrary server is still `tools/call`.

Preserve duration, explicit hint values and the permitted MCP body once, including ordered text, embedded resources, links and structured content. Never auto-open a link. Use `details.mcp_result` for an explicit error flag, failure class and complete JSON body marker. Tool errors, JSON-RPC failures and transport failures remain distinct. Hosted Codex can give status without the wire `isError` flag. Keep that flag absent. Keep plugin and environment IDs in the Codex extension.

### Codex rollouts and hosted items

A local Codex 0.177.4 probe used a fixed model and a local test server. Dynamic lookup inside `exec` produced a separate `event_msg.item_completed` with a real `McpToolCall`, arguments, annotation, result and elapsed time. Its item ID differed from the outer call ID. No parent ID was present. In a second probe a direct `exec_command` and its `CommandExecution` shared the call ID. The [rollout fixture](../../../test/Capacitor.Models.Transcripts.Tests.Unit/Harness/Codex/Fixtures/codex-code-mode.jsonl) combines shortened observations from these cases.

* Route by session, thread, active branch and turn before reconciling item IDs, call IDs and explicit source aliases. Prefer the existing response call identity when proven. A direct completion can supply exit status before the response output. Checkpoint that evidence, emit one terminal result on the authoritative output and amend it if the order reverses. If output never arrives, retain the independently reported completion at a definitive source end. Do not wait for it to replicate the call.
* Keep the outer script and its output. Emit independent call and result facts for completed nested operations even if no start was captured. Use `parent_call` only with an explicit reliable mapping to a call event and slot. Never bind by turn, overlapping time, an `exec-` prefix or identical text. An unlinked item still counts once by its own identity. Count script requests separately from observed endpoint invocations. Share no approval or token charge by nesting. A known extension item requires its own operation evidence. Preserve opaque items without guessing execution.
* In [hosted Codex](../../../src/Capacitor.Cli.Daemon/Harness/Codex/CodexNotificationMapper.cs) capture structured data before rendering. Route multiplexed `threadId` values before item lookup. Merge `item/started` and `item/completed` into one occurrence, keeping progress ephemeral. Distinguish rollout snake_case fields and PascalCase item tags from app-server camelCase. Use the [hosted fixture](../../../test/Capacitor.Cli.Daemon.Tests.Unit/Harness/Codex/Fixtures/codex-hosted-items.jsonl) to exercise a child completion while the same-ID root call is open, an explicit false MCP hint, media without a start, compaction and child activity.
* Read `fileChange.changes[].kind.type` as add, update or delete, including `move_path` on updates. Keep older scalar fixtures readable. Only confirmed changes populate `applied_changes`. `imageView` supplies a media target. `contextCompaction` supplies no invocation. `subAgentActivity` supplies lifecycle evidence only as reported. Map actual `collabAgentToolCall` requests independently.
* Hosted notifications can omit `exec`, `wait` or `request_user_input_async`. Use a correlated rollout or observed live request when available. Never synthesize completions for missing notifications. Choose one owner per occurrence and reconcile secondary evidence before emitting duplicates. Without a reliable cross-source ID keep the secondary feed out of invocation totals and flag the coverage gap.

### Kiro CLI and KAS

[KiroTranscriptEvents](../../../src/Capacitor.Models.Transcripts/Harness/Kiro/KiroTranscriptEvents.cs) accepts two formats for the same harness. Normalize from the adapter’s parsed fields before the presenter sees either format.

| Source | Call | Result |
|---|---|---|
| Kiro CLI | `AssistantMessage` block `toolUse` with `toolUseId`, `name`, `input` | `ToolResults` block `toolResult` with `toolUseId`, `content`, `status` |
| KAS `messages.jsonl` | `payload.type = tool_call` with `toolCallId`, `toolName`, `args` | `payload.type = tool_result` with `toolCallId`, `content`, optional `success` |

Reuse [KiroToolKinds](../../../src/Capacitor.Models.Transcripts/Harness/Kiro/KiroToolKinds.cs) for the aliases `fs_read`, `read`, `read_file` and `execute_bash`, `shell`. Require the appropriate arguments before producing a path or a command. Preserve structured KAS output as JSON. Missing result status leaves the outcome unknown.

KAS can write `approved` and `completed` records for the same `toolCallId` with different line IDs and timestamps. The projection derives one event ID for both records. The adapter must coalesce these observations **before** the immutable event comparison. Persist the first accepted call and its time. In the same source scope, an equivalent repeat advances the cursor and lifecycle state without a second call. Restore that state on resume. A changed name or arguments require reconciliation. Never relax the general same-ID content check or reinterpret a changed request as an approved edit.

Show one pending row until its result arrives. A failed result wins over a call record marked `completed`. A status word alone cannot establish an authenticated approval. Deduplicate repeated `usage_summary` records by the existing turn identity. Keep credits and context fill as turn evidence. Neither settles a tool nor supplies token counts.

### Commands and scripts

Recognise complete literal invocations of `cat`, `head`, `tail`, `rg`, `grep` and `ls` with known options and operands. Preserve original argv when available. Peel a shell wrapper only when the entire invocation matches. Support literal `rtk cat`, `rtk rg`, `rtk sed -n 'N,Mp'` and `rtk proxy` around a supported command. Check the entire option list, including flags after operands. Permit plain newline-separated commands only when every statement is independently understood and read-only. Preserve every requested path in order. A mixture of read and search keeps the conservative whole-call kind. Reject `sed -i`, write expressions, preprocessors, unknown flags and here-documents. Treat PowerShell as a separate language. A literal HTTP(S) GET can identify a fetch only when the recogniser rules out uploads, other methods, configuration files, multiple URLs and file output.

Reuse the tokenizer and tests in [CodexCommandClassifier](../../../src/Capacitor.Models.Transcripts/Harness/Codex/CodexCommandClassifier.cs) where useful. Its first-match behaviour can hide a write. A complete `cat a.cs` is a `read` via shell for Claude, Codex and other recognised shells, even when a native label says `execute`. A known `cat a.cs | tee copy` can describe both operations and must remain `execute` overall. Request order says nothing about concurrent completion. If any stage is uncertain, retain the complete command and omit the decomposition. Reject promotion for conditional lists, unsupported redirects, substitutions, globbing, variable expansion, ambiguous flags, unsupported wrappers and malformed quoting.

Direct JavaScript and Python runners use `via: code`. Python launched from Bash uses `via: shell` with the original command. Both retain `execute`. A conditional read or an endpoint inside a loop may run zero or many times. A bounded syntax reader can present literal hints under “Possible operations” when it can distinguish code from comments and strings. Never run, import, evaluate or query the machine to resolve them. Suppress redundant hints when genuine nested calls exist. The server's `CodexExecScriptParser` can share scanning logic after parity tests, while keeping its own analytics rules. Hints cannot enter `operations` or decide permission, trust, audit evidence or usage.

### Results

Apply each adapter’s documented terminal signals. An explicit denial or cancellation wins over a generic error. A structured error, failed patch or recognized unsuccessful exit beats a generic completion. An explicit success or a harness-defined success convention can settle success. Conflicting signals of equal strength and ambiguous free text yield `unknown`. Never treat the word “error” in file contents as failure. Keep the process exit code even when its meaning differs by tool.

Claude’s `is_error` belongs to the result block. Share a line’s `toolUseResult` only when there is exactly one result. OpenCode supplies a terminal status. Codex can report exec and patch telemetry later. The existing [CanonicalBatchAssembler](../../../src/Capacitor.Cli.Core/Transcripts/CanonicalBatchAssembler.cs) can only fold some late evidence into a held batch. On the new recording path emit `ToolResultAmended` whenever later evidence clarifies a result, regardless of flush or acknowledgement timing. A supplied top-level detail replaces that field in full. An exit code leaves an earlier duration intact. A supplied change list replaces the whole list. Never invent a result for a progress update.

### What Antigravity CLI and Pi change

The adapter study replayed local JSONL through the existing projections. Counts describe that sample. They do not test the new wire types. Hosted behaviour below comes from the daemon readers.

| Harness | Files | Calls | Result records | What the join must preserve |
|---|---:|---:|---:|---|
| Antigravity CLI (`agy`) | 92 | 252 | 252 | Four results preceded their planner in file order. All pairs agreed after sorting by step. One record still said `RUNNING`. |
| Pi | 21 | 3,768 | 3,761 | Seven calls had no matching result. One assistant entry contained twelve calls. |

**Antigravity CLI.** A `PLANNER_RESPONSE.tool_calls[]` entry contains `name` and `args`. The following `GENERIC` steps lack call ids. Keep the [projection’s step and slot ids, planner boundaries and held results](../../../src/Capacitor.Models.Transcripts/Harness/Antigravity/AntigravityTranscriptEvents.cs). Only the adapter resolves this ordering. A standalone model error stays outside tool use.

* [AntigravityToolNames](../../../src/Capacitor.Models.Transcripts/Harness/Antigravity/AntigravityToolNames.cs) already translates names and keys. Keep `antigravity.native_name` for inspection. Read `read_file.Path` or `view_file.AbsolutePath` and convert inclusive `StartLine` and `EndLine` to a range. Point `invocation.inputs` at the stored keys, such as `/command` for `run_command.CommandLine` and `/old_string` for `edit_file.Target`. Take MCP identity from `ServerName` and `ToolName` before flattening `Arguments`.
* Seventeen `DONE` commands reported nonzero exits. Decode the harness’s leading exit marker after timing headers for a matched command only. Keep the exit code and the adapter’s failure signal. Translate a `RUNNING` background reply to `ToolProgressReported` before the projection loses the status. Never encode it as a final result or a failure extension. Older rows lacking that evidence may remain unknown.
* [Hosted NDJSON](../../../src/Capacitor.Cli.Daemon/Harness/Antigravity/AntigravityNdjson.cs) already correlates by step index and waits for `DONE` or `ERROR`. Reuse those identities and classify an interrupted synthetic settlement separately. Compare operations and outcome across paths without requiring identical call ids.

**Pi.** [PiTranscriptEvents](../../../src/Capacitor.Models.Transcripts/Harness/Pi/PiTranscriptEvents.cs) emits each assistant `toolCall` block separately. Match `id` to `toolResult.toolCallId` along the result’s entry ancestry. Never borrow an answer across sibling branches. Preserve `isError` as three states, including absent. When the user runs a `bashExecution` entry, keep the generated pair and mark `invocation.actor` as `user`. Omit the actor when unknown.

* All 615 sampled edits used `path` and `edits[]`. Each edit references `oldText` and `newText` in order. One file with twenty replacements needs forty references and counts as one file. If the budget runs out, keep whole pairs and mark `invocation.partial`. Preserve each pair's operation index. Show the reported `details.diff` or `details.patch` as a bounded preview. Preserve `details.truncation.truncated` as `details.output_truncated` when true. Mark omitted non-text blocks as partial without copying image data.
* `ctx_execute` and `ctx_execute_file` supplied explicit `language` and `code` on 748 calls, including 610 Python and 89 JavaScript calls. Use `execute` with `invocation.via` set to `code`. A file supplied to a script does not prove it read or changed that file. Keep `ctx_batch_execute` as one execution with ordered command references. Treat `ctx_search` as an extension search of unknown scope. Match delivered instructions independently of the file operation.
* The [Pi MCP bridge](../../../src/Capacitor.Cli.Core/Harness/Pi/PiMcpExtensionInstaller.cs) sanitizes its registered name. On 399 results the endpoint was explicit in `details.server` and `details.tool`. Emit `details.mcp` for a recognised bridge result. The join may show the endpoint for a generic bridge call when the endpoint reproduces its registered name. Never overwrite a conflicting call identity or infer one by splitting underscores. [Pi RPC](../../../src/Capacitor.Cli.Daemon/Harness/Pi/PiRpc.cs) must extract these facts before reducing `tool_execution_end.result` to text.

## One presentation path

```text
redacted input → harness adapter → call or result facts
                                    ├─ local envelopes → shared join and presenter → desktop
                                    └─ SQLite replication or hosted journal → stored events
                                                           └─ shared join and presenter → web and mobile APIs
```

* **Shared model.** Use `Kurrent.Agent.Schema` on both sides. Keep normalisers and the portable join in `Capacitor.Models.Transcripts`, with vendor rules under `Harness/<Vendor>` and the existing registration mechanism. Build each fact from the redacted projection before display truncation. Never reopen a file or bypass a held line to enrich a call.
* **Transport.** The local recording path persists the typed events, source state and cursor together. Replicate individual immutable events in the background. The live daemon journal and `AcpEventEnvelope` need equivalent facts and server mapping. Preserve every call slot, result identity, kind, failure evidence and source through `TranscriptEnvelopes.From`. A missing fact remains absent. Format 1 stays on its original contract until the server negotiates support.

* **Shared presenter.** Put a pure `ToolUsePresenter` in a small UI-independent C# project beside the model, referenced by the desktop and server through the existing submodule. Its inputs are resolved facts, authorized text, lifecycle and display limits. Its output is a serializable `ToolView` with row key, state, group category, verb, target, mechanism, detail sections, cut flags and optional card data. The same code formats group summaries and section order. The desktop calls it locally. Server APIs return this view for web, mobile and other readers, with a summary first and authorized detail on expansion.
* **UI boundary.** Controls choose layout, focus, icons, line wrapping and safe link interactions. They never parse a vendor input to choose a label. For example, `Read`, `read` and `cat` yield the same group and target, with the shell mechanism preserved. Move the kcap MCP catalogue and existing specialized cards behind the presenter before removing their old renderers. Preserve richer question, approval, subagent and plan controls until their parity cases pass. A permission prompt always exposes the actual operation being approved.
* **Compatibility.** For older payloads apply the shared adapter to each side of the pair independently. Never rewrite existing IDs, timestamps or stored classifications. A legacy endpoint can keep its fields while new clients prefer `ToolView`. Existing analytics and policy readers retain their own rules. Test any change in the distribution of whole-call kinds explicitly.

## Validation and cost

The generated types enforce wire shape. Writer and admission checks must also verify reference scope, operation selection, scalar kind consistency, ranges, endpoint identity, terminal semantics and limits. A malformed reference loses its derived display text. A contradictory classification cannot hide the underlying command. Keep malformed optional information out of the effective view. Do not silently change an immutable payload during retry. Apply the existing admission rules for invalid base events. Count failures by reason without logging contents.

Use the earlier schema's limits as **initial kcap measurement targets** for added detail, independent of Protobuf validity. Budget 8 KiB of added UTF-8 per event, 64 input references per invocation, 32 requested file changes and 1,024 characters per target label. Bound input depth and parser work. Test 20 Pi replacements requiring 40 references. Keep whole pairs, mark partial summaries and fall back to a generic operation when necessary. Never clip an identifier or discard a base call, result, approval or charge to meet a presentation budget. For the UI, start with at most eight hints and eight previews of up to 2,048 characters each. Flag each cut separately. Measure allocation and encoded size before setting production limits.

Treat every derived value as untrusted and subject to the same redaction and access rules as its source. Use only capture-approved values. Skip derived text if decoding an embedded string could reveal a secret without another redaction pass. Resolve argument references only after visibility filtering. Summary APIs must not expose restricted inputs through targets, URLs, hints or previews. Render plain text with normal escaping. File opens, links and attachments still go through the surface’s own checks.

## Decision test

Pilot one end-to-end slice on Claude, OpenCode, Codex rollout and hosted Codex. Replay both Codex fixtures with a restart at every boundary and both feeds enabled. Require one direct call, one observed nested endpoint and an independently visible script in the rollout. Verify the child edit cannot close the root MCP call in hosted mode. Test explicit injection plus reread, a skipped shell segment, a symlink, chunked reads, changed versions, partial inventory and a missed first-turn offer. Add Kiro, Cursor, Antigravity and Pi replay fixtures for out-of-order results, nonterminal progress, branch isolation, multi-edit inputs and late MCP identity. Use reads, a failed patch, one skill, one MCP invocation and both web actions. Include the literal and ambiguous command pairs above. Run the new presenter beside current readers before retiring any of them.

| Question | Evidence required to expand |
|---|---|
| Does this remove duplicated work? | A new harness fixture for a supported action yields the same row, group, status and sections without editing desktop, mobile or web name tables. Compare local live, stored replay and server API views under identical limits. |
| Is a label trustworthy? | Review a stratified sample of redacted commands per harness. Report exact matches, false promotions, generic fallback and hint coverage separately. Require zero false promotions in the adversarial suite. Revert an unreliable recognizer to generic execution. |
| Can the stream still be trusted? | Keep format-1 goldens unchanged. For new sessions compare local replay with real canonical ingress using stable IDs, totals, stamps and source order. Require no duplicates across retry, restart or re-import. Exercise multi-call events, result-first delivery, reused ids, subagents, split amendments and missing halves. |
| Does inspection survive? | Keep failed, denied, empty, synthetic, truncated, mixed-content and unknown results distinct. Test malformed references, forged names, redacted and oversized input, unknown versions and permission prompts. No extra sensitive text in summary responses. |
| Is the cost acceptable? | Compare p50/p95 bytes, CPU and allocations per tool use against the same captured inputs, plus rates of partial detail and fallback presentation. Publish the CLI with NativeAOT and check trimming warnings. |

**Rollout.** The shared packages, admission checks and readers must be available before sending the new wire shapes. Pure normalisation and presentation work can proceed against these fixtures independently of SQLite. New append-only usage and amendment delivery needs the recording protocol and durable server receipts. Pin the recording mode per session and negotiate it separately from format 1. During an outage, stay in the chosen mode. Pilot the three canonical transcript vendors, then verify hosted journal parity and expand by adapter. Retire per-surface parsers only after equivalent replay and access checks pass.
