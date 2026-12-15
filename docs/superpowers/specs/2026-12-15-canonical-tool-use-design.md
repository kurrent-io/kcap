# Canonical tool use

**Draft for [AI-4410](https://linear.app/kurrent/issue/AI-4410) · 15 December 2026**

[Writer schema and examples](canonical-tool-use.v1.schema.json) · [Glossary](../../../CONTEXT.md) · [Canonical transcript ingress](2026-11-16-canonical-transcript-ingress-design.md)

A reader should see the same file, range, outcome and output whether an agent used Claude’s `Read`, OpenCode’s `read` or a simple shell command. They should also be able to see exactly what the agent asked the harness to run. A command that might change a file must never disappear behind a read label.

**Recommendation.** Normalize the meaning of each call and result on the recording client. Carry those facts in an optional `extensions.kcap_tool` block on the two existing events. Join them into one tool use as they arrive. One shared C# presenter produces the row, group summary and expanded sections for all surfaces. Keep the recorded name, input, output and vendor fields for inspection, compatibility and evidence.

AI-4410 gives the recorder a place to do this for hosted sessions. The same projection must work in a terminal session, on import and on replay. Dispatch stamps still identify the sender of a user message. They play no part in matching a tool result.

## What a reader sees

| Recorded request | Example row | What expansion adds |
|---|---|---|
| Claude `Read(file_path="a.cs")` or OpenCode `read(filePath="a.cs")` | Read **a.cs** | Range if known, recorded contents |
| Codex `exec_command` or Claude `Bash` with `cat a.cs` | Read **a.cs** · shell | Exact command, exit code if reported, output |
| `cat a.cs \| tee copy` | Ran a command · shell | Entire pipeline, including the write |
| A script with a conditional read and two MCP calls | Ran JavaScript | Script, possible operations in source order, one combined result |
| `Skill("review")` | Used skill **review** | Arguments and response |
| `cat skills/review/SKILL.md` | Read **skills/review/SKILL.md** · shell | No claim that the skill ran |
| MCP `issues.get_issue` | Called **issues.get_issue** | Named server and tool, arguments and response |
| `WebSearch` or a Codex search action | Searched the web for **acp tool kinds** | Reported hits if any. A status alone supplies none |
| `WebFetch` or a Codex `openPage` action with a URL | Fetched **example.org/docs** | Recorded URL and returned content |
| Patch requesting changes to two files, explicitly rejected | Edit denied · **2 files requested** | Proposed patch and reason. No files counted as changed |

A running call says “Reading a.cs”. A failed one says “Read failed · a.cs”. A result with no success signal says “Read a.cs · outcome unknown”. The same presenter owns these distinctions everywhere. Tight layouts can omit optional detail.

## What exists

At CLI `ad51b9d5a` and server `5291655381` with the subagent and Kiro changes through `a97d3a275`, the event shape and broad categories are already shared. Meaning still gets reconstructed downstream.

* [TranscriptProjection](../../../src/Capacitor.Models.Transcripts/TranscriptProjection.cs) builds `AssistantToolCallsGenerated` with one or more `ToolCallInfo` values and `ToolResultReceived` with a `call_id`. The [ten ACP kinds](../../../src/Capacitor.Models.Transcripts/AcpToolKind.cs) deliberately collapse web search and fetch. Claude keeps `Bash` as `execute`, while Codex refines some commands. Changing those classifications would change existing consumers.
* [TranscriptEnvelopes.From](../../../src/Capacitor.Cli.Core/TranscriptEnvelopes.cs) passes the name and arguments to desktop chat, omits the kind and error evidence on this path, and caps result text at 4,096 UTF-16 units. [ToolSummary](../../../src/Capacitor.App/ViewModels/ToolSummary.cs), [ToolDetail](../../../src/Capacitor.App/ViewModels/ToolDetail.cs), `ToolInspection` and `ToolCards` recover details. A name-based table cannot distinguish a Codex web search from opening a page.
* On the server, `ToolCallPair` and `SessionToolCallMapping` read the first call. `ToolInputViewMapping`, `ToolResultViewMapping`, `ChatToolTarget`, the web timeline and mobile `ToolLabels` each make display decisions. Mobile’s expanded response has a separate 16,000-unit cap. Sending a category alone leaves the duplicate work in place.
* [CanonicalVendors](../../../src/Capacitor.Cli.Core/Transcripts/CanonicalVendors.cs) enables Claude, OpenCode and Codex when the server supports canonical batches. Other transcript producers, hosted journal frames and old clients still need a path. Server Core already references `Capacitor.Models.Transcripts` through `src/cli`.

### Why this boundary

| Option | Trade-off |
|---|---|
| Normalize only when the server reads history | Helps old data immediately. Local and offline chat still need the rules, and harness changes still reach the server. Use the shared reader here for compatibility. |
| Replace the two events with a completed pair | Makes a settled row simple. Loses live starts and unanswered calls unless a new lifecycle, persistence contract and migration are introduced. |
| Add fields to `Kurrent.Agent.Schema` | Attractive once the vocabulary is stable. Strict older ingress rejects unknown protobuf fields, so rollout would require coordinated schema pins and negotiation. |
| **Add a versioned extension to each event** | Keeps streaming, ids, retries and native inspection. Costs bytes and requires validation. The existing protobuf extension map carries the block through format 1. |

A local probe projected a Claude read failure, an OpenCode read success and a Codex web search with a synthesized result. Injecting the proposed blocks into the six payloads, formatting with `CanonicalEventJson` and parsing with strict protobuf settings preserved them. Removing each block restored the original serialized payload. The examples added 128–129 bytes per call event and 82–104 per result before compression. This checks payload compatibility only. Real ingress, storage, API responses and client rendering still need an end-to-end test.

## Wire contract

The [JSON Schema](canonical-tool-use.v1.schema.json) describes the **value** of `payload.extensions.kcap_tool`. The outer event already supplies stream, timestamps, native name, ACP kind, arguments, result body and ids. Keep those fields intact. Never use the server-owned `capacitor` or `capacitor_turn` blocks.

For a shell call with `call_id = c7` and `arguments.cmd = "cat a.cs"`, the call event carries this block.

```json
{
  "v": 1,
  "calls": [{
    "via": "shell",
    "action": { "kind": "file.read", "path": "a.cs" },
    "input": [{ "role": "command", "arg": ["cmd"] }]
  }]
}
```

The matching result event has `call_id = c7` and keeps its existing text in `result`. If the harness reports exit code 2, the block can be this small.

```json
{
  "v": 1,
  "result": { "origin": "reported", "outcome": "failed", "exit_code": 2 }
}
```

* `calls[i]` describes `tool_calls[i]` in the **same event**. Require equal lengths and preserve order through all projections. An unrecognized call gets its own `other` entry. A missing slot invalidates the block. Never shift subsequent entries. A result block belongs to exactly one result event and can be built without remembering the call.
* `via` records the mechanism. `action.kind` records the request. Native tools name the operation directly. A specific action via shell is a literal interpretation of a command. `hints` are weaker observations within an otherwise generic command or script. They never create events, child calls, results, charges or counts.
* `input` describes how to show existing arguments without copying a patch or script. A shared reader follows literal keys and array indices from that call’s arguments only. For example, `["edits",0,"old_string"]` supplies a before value. Only a string, or an argv string array for a command, qualifies. Preserve argv boundaries. A broken reference falls back to generic input. A shell action without a usable command cannot lead with an inferred label.
* The existing result string is the primary body. `previews` supply bounded, ordered extracts for structured output such as stderr or MCP text blocks when the primary body lacks that presentation. Keep the original available subject to the same access and display limits. Distinguish absent, empty, redacted and truncated content. `partial` means the summary omitted information. `truncated` marks an individual preview. Transport and UI cuts are separate flags on the view.
* Omitted facts are unknown. `changes` on the call lists requested changes. On a result it lists only changes the harness reports as applied. An explicit empty list means none. An unsuccessful patch with no report leaves changes unknown. Keep write, create, edit, delete and move distinct. Never infer a create from a write or a diff from a short output.

### One tool use in memory

The join produces this read model for both server and desktop. Each half combines the existing envelope with its decoded facts. Consumers can use this model without decoding native arguments. A separate inspection request can still retrieve the authorized original.

```text
ToolUse
  key          session, agent stream, call event id, slot
  call         call id, recorded name, ACP kind, time, actor, via, action, inputs, hints
  progress?    latest nonterminal observation
  result?      result event id, time, outcome, origin, output, previews, measurements, changes
  state        pending | answered | missing | unavailable
```

The example above yields one answered `file.read` via shell, with a failed outcome and exit code 2. The presenter shows “Read failed · a.cs”, then `cat a.cs` and the returned text on expansion. Group counts include one attempted read and zero completed reads. No event holds a copy of the joined model.

### Identity and time

Key the row by the existing session and agent stream, call event id and zero-based slot. Use the producer’s stable sequence plus slot for a local journal until the event identity is available. Use a nonempty call id **within that stream** for correlation. Deduplicate event ids before pairing. Reconcile an ephemeral update by its existing item id.

In stream order, attach a result to the single unanswered matching call. Retain out-of-order halves until the ordered history is available. A reused id after settlement starts another occurrence. If ids collide among open calls, are absent or leave an orphan, preserve the separate records with unresolved status. Never guess from nearby text, tools, timing or a dispatch. A bounded page can ask for the other half using the row key. A closed page alone cannot prove the session ended.

A live, unanswered call is pending. Permission state can overlay it. A `terminal: false` observation updates progress and leaves the call open. It carries `outcome: unknown` and cannot supersede a terminal answer. Omission of `terminal` means true. An ended session without a terminal answer shows “No final result recorded”. A terminal answer with insufficient evidence settles as `unknown`. A result outside a loaded slice is “Result unavailable” until resolved. None of those states is success. A late matching result updates the same row.

### Parent sessions and replay

Keep the recording stream in the row key even when the UI later nests the session under a parent. The recorder can learn the parent after both streams already contain events. That link changes where the row appears. It cannot identify the spawning tool call or supply its result. A parent and child can both have a `call_1`.

* **Antigravity** can record a spawn as `GENERIC`. A `run_workflow` call can start several workers. Use the existing [conversation lineage](../../../src/Capacitor.Cli.Core/Harness/Antigravity/AntigravityLineage.cs) and older `INVOKE_SUBAGENT` links. A worker’s tool results belong to the worker. Keep the workflow’s own answer separate.
* **Cursor** can record a live child as a session of its own, then [link it to its parent](../../../src/Capacitor.Cli.Recording/SubagentParentLink.cs). Import can instead read [a nested transcript](../../../src/Capacitor.Cli.Core/Harness/Cursor/CursorSubagentTranscript.cs) under the parent with a child `agent_id`. Respect each route’s existing event scope. Never merge rows across streams by tool name, call id or rendered text. A trailing turn-end line can emit zero events. The import ledger owns resume progress independently of the last tool row.
* **Kiro Crew** can identify the spawning chat through `parent_session_key`. The [Crew resolver](../../../src/Capacitor.Cli.Core/Harness/Kiro/KiroCrewParentResolver.cs) maps that chat to the relevant session. Keep chat keys and parent associations out of the tool payload.

## Normalization rules

Each harness adapter owns native names, namespaces, argument spellings, result conventions and synthetic records. It produces typed facts from the captured event or from the existing projection while the structured fields are still available. Common code owns action types, command interpretation and presentation. No new reader of a vendor transcript.

| Action | Required evidence and limits |
|---|---|
| `file.read` | A single literal path. Convert a known line offset to a one-based `first_line`. Omit byte offsets and unknown units. Keep the path as recorded. |
| `file.change` | Concrete targets from an edit, write or parsed patch. Keep multi-file order and both ends of a move. Tag before/after strings, content or patch by argument reference. |
| `file.search`, `file.list` | Content query versus file enumeration. `rg foo src` searches contents, `rg --files` lists paths. An unknown search scope stays absent. |
| `skill.use` | A dedicated invocation or equally explicit harness record with a skill name. Reading instructions and mentioning a skill in prose provide no invocation evidence. |
| `mcp.call` | An explicit server and tool from the adapter, including a recognized qualified name. Preserve the original spelling. A known endpoint may yield a more specific action with the `mcp` identity retained. Never split ambiguous `server_tool` names on underscores or treat an arbitrary `query` argument as web search. |
| `tool.search`, `web.search`, `web.fetch` | Identify the registry, query or URL by operation. Codex `web_search_call` requires inspecting `action.type`. An open-page reference without a recorded URL stays generic. A synthetic completion reports status only. |
| `command.run`, `code.run`, `other` | Preserve the command, script or arguments. Keep an unfamiliar tool visible by recorded name. ACP titles are display text, so a title alone cannot identify a built-in tool. |

### Kiro CLI and KAS

[KiroTranscriptEvents](../../../src/Capacitor.Models.Transcripts/Harness/Kiro/KiroTranscriptEvents.cs) accepts two formats for the same harness. Normalize from the adapter’s parsed fields before the presenter sees either format.

| Source | Call | Result |
|---|---|---|
| Kiro CLI | `AssistantMessage` block `toolUse` with `toolUseId`, `name`, `input` | `ToolResults` block `toolResult` with `toolUseId`, `content`, `status` |
| KAS `messages.jsonl` | `payload.type = tool_call` with `toolCallId`, `toolName`, `args` | `payload.type = tool_result` with `toolCallId`, `content`, optional `success` |

Reuse [KiroToolKinds](../../../src/Capacitor.Models.Transcripts/Harness/Kiro/KiroToolKinds.cs) for the aliases `fs_read`, `read`, `read_file` and `execute_bash`, `shell`. Require the appropriate arguments before producing a path or a command. Preserve structured KAS output as JSON. Missing result status leaves the outcome unknown.

For example, KAS can write `approved` and `completed` call records with different line ids for one `toolCallId`. The projection gives them the same event id. Show one pending row until the matching result arrives. A failed result must still display failure even if a call record said `completed`. A repeated `usage_summary` belongs to the turn and cannot settle a tool or charge it twice.

### Commands and scripts

Start with complete, literal invocations of `cat`, `head`, `tail`, `rg`, `grep` and `ls` with recognized options and operands. Preserve original argv when available. Peel a known shell wrapper only when the entire invocation matches. Support `rtk` only for tested, explicitly understood forms. Treat PowerShell as its own language. A single literal HTTP(S) GET can qualify for `web.fetch` only if the recognizer rules out uploads, other methods, configuration files, multiple URLs and file output.

Reuse the tokenizer and tests in [CodexCommandClassifier](../../../src/Capacitor.Models.Transcripts/Harness/Codex/CodexCommandClassifier.cs) where useful. Its first-match result alone is insufficient. In a local probe `cat a.cs && cat b.cs` and `cat a.cs | tee copy` both classified as just a read of `a.cs`. `rtk cat a.cs` was generic. For the first release, reject pipelines, lists, redirects, substitutions, globbing, variable expansion, ambiguous flags, unsupported wrappers and malformed quoting for promotion. Even a successful command does not establish every filesystem effect.

JavaScript and Python retain the outer execution. A direct code runner uses `via: code`. A Python interpreter launched in Bash uses `via: shell` and `command.run` with the original command. Extract optional hints only for tested literal forms, such as an explicit `tools.exec_command` with a constant command or a literal `Path(...).read_text()`. Never run, import, evaluate or query the machine to resolve code. Use a bounded syntax reader that skips comments and string contents. When a language has no reliable reader, emit no hints.

For example, a script may skip a read and invoke one endpoint several times in a loop. This describes what appears in the source.

```json
{
  "v": 1,
  "calls": [{
    "via": "code",
    "language": "javascript",
    "action": { "kind": "code.run" },
    "input": [{ "role": "code", "arg": ["input"] }],
    "hints": [
      { "kind": "file.read", "path": "a.cs" },
      { "kind": "mcp.call", "mcp": { "server": "issues", "tool": "get_issue" } }
    ]
  }]
}
```

Show the hints under “Possible operations”. If the harness supplies genuine nested calls with their own identities, render the real records and suppress duplicate hints. The server’s `CodexExecScriptParser` already scans written operations for analytics. Extract reusable scanning into the shared leaf with parity fixtures. Keep its counting rules separate. Neither static calls nor shell hints can decide permissions, trust, audit evidence or tool usage metrics.

### Results

Apply each adapter’s documented terminal signals. An explicit denial or cancellation wins over a generic error. A structured error, failed patch or recognized unsuccessful exit beats a generic completion. An explicit success or a harness-defined success convention can settle success. Conflicting signals of equal strength and ambiguous free text yield `unknown`. Never treat the word “error” in file contents as failure. Keep the process exit code even when its meaning differs by tool.

Claude’s `is_error` lives on the result block. Share a line’s `toolUseResult` only when there is exactly one result. OpenCode supplies a terminal status. Codex can supply separate exec and patch telemetry. Derive the final block after same-batch amendments in [CanonicalBatchAssembler](../../../src/Capacitor.Cli.Core/Transcripts/CanonicalBatchAssembler.cs). A later batch cannot amend an already stored event today. Leave unsupported facts unknown and test that split explicitly. Do not wait to post a call, rewrite stored history or invent a result for an ACP update that emitted none.

### What Antigravity CLI and Pi change

Replaying local JSONL through the existing projections tested the following cases. These observations describe the sample. Hosted behavior below comes from the daemon readers.

| Harness | Files | Calls | Result records | What the join must preserve |
|---|---:|---:|---:|---|
| Antigravity CLI (`agy`) | 92 | 252 | 252 | Four results preceded their planner in file order. All pairs agreed after sorting by step. One record still said `RUNNING`. |
| Pi | 21 | 3,768 | 3,761 | Seven calls had no matching result. One assistant entry contained twelve calls. |

**Antigravity CLI.** A `PLANNER_RESPONSE.tool_calls[]` entry contains `name` and `args`. The following `GENERIC` steps lack call ids. Keep the [projection’s step and slot ids, planner boundaries and held results](../../../src/Capacitor.Models.Transcripts/Harness/Antigravity/AntigravityTranscriptEvents.cs). Only the adapter resolves this ordering. A standalone model error stays outside tool use.

* [AntigravityToolNames](../../../src/Capacitor.Models.Transcripts/Harness/Antigravity/AntigravityToolNames.cs) already translates names and keys. Keep `antigravity.native_name` for inspection. Read `read_file.Path` or `view_file.AbsolutePath` and convert inclusive `StartLine` and `EndLine` to a range. Point `input` at the **stored** keys, such as `command` for `run_command.CommandLine` and `old_string` for `edit_file.Target`. Take MCP identity from `ServerName` and `ToolName` before flattening `Arguments`.
* Seventeen `DONE` commands reported nonzero exits. Decode the harness’s leading exit marker after timing headers for a matched command only. Keep the exit code and the adapter’s failure signal. A `RUNNING` background reply needs `terminal: false` before the projection loses that status. Older rows lacking that evidence may remain unknown. Keep this fact in `kcap_tool`, since existing readers interpret an Antigravity result extension as a failure.
* [Hosted NDJSON](../../../src/Capacitor.Cli.Daemon/Harness/Antigravity/AntigravityNdjson.cs) already correlates by step index and waits for `DONE` or `ERROR`. Reuse those identities and classify an interrupted synthetic settlement separately. Compare action and outcome across paths without requiring identical call ids.

**Pi.** [PiTranscriptEvents](../../../src/Capacitor.Models.Transcripts/Harness/Pi/PiTranscriptEvents.cs) emits each assistant `toolCall` block separately. Match `id` to `toolResult.toolCallId` along the result’s entry ancestry. Never borrow an answer across sibling branches. Preserve `isError` as three states, including absent. When the user runs a `bashExecution` entry, keep the generated pair and mark `actor: user`. Omit the actor when unknown.

* All 615 sampled edits used `path` and `edits[]`. Each edit references `oldText` and `newText` in order. One file with twenty replacements needs forty references and counts as one file. If the budget runs out, keep whole pairs and mark `partial`. Show the reported `details.diff` or `details.patch` as a bounded preview. Preserve `details.truncation.truncated` as `output_truncated` when true. Mark omitted non-text blocks as partial without copying image data.
* `ctx_execute` and `ctx_execute_file` supplied explicit `language` and `code` on 748 calls, including 610 Python and 89 JavaScript calls. Map these to `code.run`. A file supplied to a script does not prove it read or changed that file. Keep `ctx_batch_execute` as one execution with ordered command references. Treat `ctx_search` as an extension search of unknown scope. Reading `SKILL.md` remains a file read.
* The [Pi MCP bridge](../../../src/Capacitor.Cli.Core/Harness/Pi/PiMcpExtensionInstaller.cs) sanitizes its registered name. On 399 results the endpoint was explicit in `details.server` and `details.tool`. Emit `result.mcp` for a recognized bridge result. The join may refine a generic matching bridge call into `mcp.call` when the endpoint reproduces its registered name. Never overwrite a conflicting call identity or infer one by splitting underscores. [Pi RPC](../../../src/Capacitor.Cli.Daemon/Harness/Pi/PiRpc.cs) must extract these facts before reducing `tool_execution_end.result` to text.

## One presentation path

```text
redacted input → harness adapter → call or result facts
                                    ├─ local envelopes → shared join and presenter → desktop
                                    └─ batch or journal → stored events
                                                           └─ shared join and presenter → web and mobile APIs
```

* **Shared model.** Place the typed contract, source-generated codec and adapters in `Capacitor.Models.Transcripts`, with vendor rules under `Harness/<Vendor>`. Reuse the existing projection registration. Build the extension from the redacted projection at finalization on live, import and spool paths. The replay constructor must apply the producer’s capture decision. Nothing here reads a fresh file, fetches a URL or bypasses a held line.
* **Transport.** Format 1 carries the new slug unchanged. The daemon’s journal lane needs optional equivalent call and result fields on `AcpEventEnvelope` and the server frame mapping. Populate before display truncation. `TranscriptEnvelopes.From` must preserve the facts, call slot, identity, existing kind and failure information through local and replay paths. A missing fact stays absent. Sequence, acknowledgement and dispatch rules stay intact.
* **Shared presenter.** Put a pure `ToolUsePresenter` in a small UI-independent C# project beside the model, referenced by the desktop and server through the existing submodule. Its inputs are resolved facts, authorized text, lifecycle and display limits. Its output is a serializable `ToolView` with row key, state, group category, verb, target, mechanism, detail sections, cut flags and optional card data. The same code formats group summaries and section order. The desktop calls it locally. Server APIs return this view for web, mobile and other readers, with a summary first and authorized detail on expansion.
* **UI boundary.** Controls choose layout, focus, icons, line wrapping and safe link interactions. They never parse a vendor input to choose a label. For example, `Read`, `read` and `cat` yield the same group and target, with the shell mechanism preserved. Move the kcap MCP catalogue and existing specialized cards behind the presenter before removing their old renderers. Preserve richer question, approval, subagent and plan controls until their parity cases pass. A permission prompt always exposes the actual operation being approved.
* **Compatibility.** An absent, unsupported or invalid block uses one shared adapter over the existing stored payload. Apply it separately to each half so a call from an old CLI can pair with a new result. A legacy endpoint can keep its existing fields while new clients prefer `ToolView`. Local clients with only an older, lossy envelope show what was captured. No re-import, backfill, change to `TranscriptIds` or new event type. Existing analytics, evidence and policy readers remain authoritative for their own purposes.

## Validation and cost

Use the schema for writer fixtures. Runtime readers validate the version, event type, slot count, field types, lengths and references, ignoring unfamiliar optional fields. Treat a future required shape as another version. Strip a malformed optional block at ingress and count a reason without recording content. If the base event itself is invalid, existing refusal rules still apply. An old server that preserves an unchecked block is why readers validate too.

Start with an **8 KiB serialized UTF-8 budget per extension** and the smaller per-field limits in the schema. Drop optional previews and hints first, setting `partial`. Never shorten an identity or silently omit a target. Fall back to generic input for an oversized action and omit the block if it still cannot fit or would overflow a batch. Keep the original event. Bound parser work by input length, depth and item count. Measure the serialized bytes and allocation cost before choosing final limits.

Treat every derived value as untrusted and subject to the same redaction and access rules as its source. Use only capture-approved values. Skip derived text if decoding an embedded string could reveal a secret without another redaction pass. Resolve argument references only after visibility filtering. Summary APIs must not expose restricted inputs through targets, URLs, hints or previews. Render plain text with normal escaping. File opens, links and attachments still go through the surface’s own checks.

## Decision test

Pilot one end-to-end slice on Claude, OpenCode and Codex. Add Antigravity and Pi replay fixtures for out-of-order results, nonterminal progress, branch isolation, multi-edit inputs and late MCP identity. Use reads, a failed patch, one skill, one MCP invocation and both web actions. Include the literal and ambiguous command pairs above. Run the new presenter beside current readers before retiring any of them.

| Question | Evidence required to expand |
|---|---|
| Does this remove duplicated work? | A new harness fixture for a supported action yields the same row, group, status and sections without editing desktop, mobile or web name tables. Compare local live, stored replay and server API views under identical limits. |
| Is a label trustworthy? | Review a stratified sample of redacted commands per harness. Report exact matches, false promotions, generic fallback and hint coverage separately. Require zero false promotions in the adversarial suite. Revert an unreliable recognizer to generic execution. |
| Can the stream still be trusted? | Run real canonical ingress and golden comparisons with the new block removed. Require unchanged old payloads, event ids, usage, stamps and order, and no duplicates across retry, restart, mixed versions, raw fallback or re-import. Exercise multi-call events, result-first delivery, reused ids, subagents, split amendments and missing halves. |
| Does inspection survive? | Keep failed, denied, empty, synthetic, truncated, mixed-content and unknown results distinct. Test malformed references, forged names, redacted and oversized input, unknown versions and permission prompts. No extra sensitive text in summary responses. |
| Is the cost acceptable? | Compare p50/p95 bytes, CPU and allocations per tool use against the same captured inputs, plus batch fallback and dropped-block rates. Publish the CLI with NativeAOT and check trimming warnings. |

**Rollout recommendation.** Ship tolerant readers and compatibility fixtures first. Enable writers for supported transcript routes after the ingress checks pass. Add the journal mapping before claiming hosted parity. Migrate each surface against the shared fixtures and delete its superseded tool rules. Turning off extension emission must leave all base events usable. Additional script recognition can ship independently of this migration.
