# Record sessions locally and replicate canonical events

**Status** · Proposed for review, 15 December 2026. Covers the kcap recorder, CLI, daemon and server ingress.

A session is **recorded** when its redacted events and the state needed to continue have committed to SQLite on the recording machine. It is **synced** through the last consecutive event the server has durably accepted. The user keeps the local history after sync.

Consider a laptop that goes offline during a Codex turn. The user finishes the turn, closes the terminal and opens the same session tomorrow. kcap can show what it recorded, pair the next tool result with the right call and record the next turn while still offline. When the connection returns, the server receives both turns in order. It makes no difference whether the network carried one event or a hundred at a time.

## Decisions and scope

We chose durable local history, client-side normalisation and background replication of individual immutable events. The daemon is the preferred host. The same recording code runs in `kcap watch` on a machine or profile the daemon doesn't serve. Local and server readers share the canonical contracts. The server owns admission, attribution and enrichment.

This proposal supersedes the delivery and recovery approach in *Canonical transcripts — send or wait* (14 December). It retains canonical-only delivery and actionable notices. It builds on [canonical ingress](2026-11-16-canonical-transcript-ingress-design.md) and [daemon recording and terminal steering](2026-11-05-daemon-recording-and-terminal-steering-design.md). Their existing event IDs, capture rules, ownership and dispatch checks remain in force.

**Proposed first scope.** Start with new Claude, Codex and OpenCode transcript sessions, including their subagents, lifecycle and ordinary imports. These are the current `CanonicalVendors`. Include the CLI and desktop status surfaces. Full offline browsing, replacing the local edition's server, migrating the remaining vendors, syncing history down from another computer and changing agent control or live PTY traffic are separate work. A local replay must nevertheless reconstruct the recorded conversation without contacting the server.

### Approaches considered

| Approach | What it buys | What it costs |
| --- | --- | --- |
| Keep a path and a cursor, then catch up from the vendor file | Little extra disk use | Every cold projection depends on the old file, its redaction and the time to replay it. A deleted file can take unsent history with it. |
| Keep an outbox of prepared batches and a checkpoint | Cheap retries and bounded storage after delivery | Acknowledgement discards local history. Encoding batch boundaries into the record keeps delivery timing involved in usage and amendments. |
| **Keep local event streams and replicate from them** | Offline recording, durable stamps, local replay and one recovery path for every sender | kcap becomes responsible for storage, schema compatibility, retention and deletion. The server needs a stream protocol. |

## What resume needs

Today `TranscriptRecorder.ConnectAndSeedAsync` asks the server where to start. `RecorderCanonicalRoute` reconstructs a projection by reading the prefix of the transcript. A failed send can discard the route. Even a complete prefix cannot tell `CanonicalBatchAssembler` where earlier acknowledgements fell. The raw server path also relied on a per-stream normaliser cache which a restart could lose.

Two examples show why local history and a recording checkpoint serve different purposes.

* Codex writes `web_search_end` with a call ID. The projector queues that ID and emits nothing. The next search record can omit the ID and emit **two** events, a call and a result. A crash between the lines must preserve the queued ID. A lost network reply between the events must preserve the result.
* Claude uses earlier usage to recognise echoes and tracks an unanswered prompt so a later sibling can retract it. Retrying an upload must never cause the recorder to decide either question again.

The local history answers *what happened*. The private checkpoint answers *how to interpret the next input*. The checkpoint can contain information that never belongs on the wire.

## Local recording

```text
Vendor source → capture and redact → project and stamp → SQLite commit
                                                             │
                                        ┌────────────────────┴────────────┐
                                        ▼                                 ▼
                               local read models                background replicator
                                                                          │
                                                                          ▼
                                                               server canonical ingress
```

### Ownership and ordering

Give each recording identity an owner-only SQLite database scoped by configuration root, profile, destination server, tenant and stable account. A token refresh preserves that identity. A different login or server cannot inherit its queue. An offline start uses the last configured identity and its capture policy. If either is missing, show setup required before recording. Credentials never enter the history.

Keep a content-free source-to-identity binding beside the machine's recorder claims, keyed by vendor and stable source identity. Check it before opening the vendor transcript. Switching accounts, destinations or profiles cannot silently reread the file into a different store. A mismatch stops automatic capture for that source, including its tail. To copy a permitted session to a different identity the user must explicitly select it for import and confirm the destination and historical scope. Normal exclusions, disable markers, ownership and privacy checks still apply. An unattended import skips a mismatch.

Within that store use one ordered replicated stream per **kcap session**, including events from nested child sources recorded as part of that session. This gives start, child activity, root activity, end and subsequent resume a common order. A source is the vendor session and optional agent within it. Each source has its own cursor, projection state and recording claim. A session keeps its minted or derived `KcapSessionIds` identity across resume. The writer mints a random recording ID once when it creates the stream and persists it with the session. Positions from different recordings are incomparable.

A child recorded as a session in its own right keeps its own recording ID, stream, checkpoint and call scope. Learning its parent later adds a relationship. It never moves events between recordings, rewrites IDs or makes a worker's result settle a parent call. Imports that already record the child under a parent keep their original source identity. A parent link alone cannot prove two recordings are duplicates.

| Progress | Owner | Meaning |
| --- | --- | --- |
| Input cursor | Source | First unread complete record, including a verified byte offset for append-only files or the vendor's native cursor |
| Continuation state | Source | Versioned state after precisely that input prefix, including its source identity and claim generation |
| Local stream head | Session | Last committed event position, initially −1 |
| Replication checkpoint | Destination and recording ID | Last consecutively accepted local position, initially −1 |

**Ordering.** Preserve input order within each source. Across independent sources, SQLite commit order determines playback. Start precedes the run's activity and a child carries its parent reference. There is no requirement to reproduce the thread schedule after a restart. Compare independent streams by their source order and causal relationships.

Use the existing claims and handoff rules to choose one writer per source. Check the claim generation and disabled marker again at commit. A takeover advances the generation so a stalled predecessor cannot commit. A healthy recorder keeps its claim alive through idle periods and outages. Server reachability, including the daemon's `WatcherDetach` probe, cannot decide whether an eligible local recorder starts or stays alive. Server connection health governs replication separately. Preserve the distinction between a hosted source and a terminal session eligible for watcher takeover. A hook, import or final drain encountering a live owner asks it to drain or defers. It never opens a parallel sender.

### What commits together

1. Respect capture exclusions, consent and session disablement before reading. Read complete records with file sharing that permits the vendor to keep writing. Redact decoded values before canonical projection and storage.
2. From the saved state, compute the next events and continuation in isolation. This includes a hosted row's dispatch, local or unplaced stamp. Keep redaction, file reads and network I/O outside the SQLite write transaction.
3. In one transaction, compare the expected session and source versions, append any new immutable events and persist the new cursor, state changes and consumed stamp matches. Include a mapping from each completed input range to the last stream position required for that range. An input producing zero events still commits its state. A single input producing several events commits them together.
4. Publish the new in-memory state and retire consumed input-log evidence only after commit. After a collision, ambiguous commit or crash, reload the committed versions before consuming any more input. A concurrent child append can change the session head without invalidating another source's input.

The hosted dispatch matcher may inspect the original line in memory for a record the capture gate admitted. `InputLogStamper` compares it with the hash of the pasted input. Comparing two redacted prompts can falsely identify their author. Persist only the match evidence and the resulting stamp, never the original text. A retry reuses the committed match. A held line consumes no match. A capture-loss marker carries no stamp.

A short transaction may cover multiple inputs for efficiency. Its boundaries have no effect on event identity, payload or meaning. A redaction timeout holds that source at the line and retries under the existing longer budget. A permanently unreadable or oversized record follows the existing numbered capture-loss rule. A projection failure blocks the source and reports the first affected record. No raw fallback, skipped gap or fabricated success is allowed.

### What the recorder can prove

Use the [tool and skill rules](2026-12-15-canonical-tool-use-design.md) at the source. Persist the active discovery boundary, snapshot IDs by basis, version identities, turn-local read ranges, pending direct-call evidence and proven item aliases with the cursor. Keep path resolution and content matching local. Use only approved identifiers and bounded match state. Never retain raw instruction text in the checkpoint. A restart of the recorder can continue the same discovery interval. A fresh harness launch must establish visibility again.

Append `SkillsAvailable` on the first observation and changes. Keep materialization separate from the visible catalogue and turn offers. A lost catalogue invalidates earlier certainty. Append `SkillLoaded` when delivery evidence arrives, even after a call has synced. Derive its ID from the source observation, skill identity and occurrence, independent of batch or restart. Count correlated evidence once in the projection. An import without contemporaneous evidence leaves versions and visibility unknown. None of these observations needs an agent-facing tool or blocks a live request.

For hosted Codex, route by thread before committing the item and its aliases. A permitted rollout can supplement app-server coverage. Choose an authoritative source for each fact and deduplicate by proven identity across the two cursors. Never use order across feeds as a parent link. A missing rollout limits what the recorder can observe. The live lane still records decision evidence in session history independently.

### Storage and resume

Use [Eventuous SQLite](https://eventuous.dev/dotnet/infra/sqlite/) as the preferred store. Pair the session stream with private streams of source state changes and periodic snapshots. Use an expected-version, atomic multi-stream append for history and progress. Advance a private session control stream on every commit, takeover and disable. Compare its version even on a state-only commit so a concurrent disable or takeover defeats a stale append. A subscription checkpoint written later cannot stand in for this transaction.

Only the session stream is eligible for upload. Bound recovery by snapshotting after a configured amount of state change and compacting covered private deltas. Index growing sets such as seen IDs incrementally. Avoid rewriting a session-sized set with every line. Save only redacted state. Include pending calls, usage members, search IDs, pending patches, Claude echo and retraction state, and the evidence needed for idle detection, secondary roots, PR detection and stamp recovery. A reader may rebuild auxiliary indexes from local events wherever those events carry enough information.

On ordinary resume, verify the source identity and the saved boundary, restore the snapshot and remaining deltas, then seek directly to the cursor. For append-only files save a file identity, length at the cursor and a fingerprint around the last complete record. A moved file must still match. For rewritable or database-backed inputs use the harness's own mapping, revision and stable record IDs. A byte offset alone cannot certify an arbitrary rewrite.

For a missing or incompatible checkpoint, migrate it or reconstruct it from a verified vendor prefix under the original capture rules, checking the regenerated event IDs against local history. Suppress side effects during reconstruction. If a source is missing, shorter, changed or unverifiable, keep its history readable and replicable and report where capture stopped. A checkpoint cannot recover input the recorder never captured. Never guess a new cursor from the server or overwrite an existing stream.

### Worked example

Assume the server has accepted position 41 and the recorder reaches the following Codex records. The positions are local to this recording.

| Input or interruption | Durable local result | Server progress |
| --- | --- | --- |
| Line 80, `web_search_end` for call A | Cursor 81, A queued, head 41 | 41 |
| Recorder crashes and restarts offline | Restore A and seek to line 81 | 41 |
| Line 81, search with no ID | Call A at 42 and result A at 43, cursor 82, queue empty | 41 |
| Server stores 42, reply lost | Both events still available, client remembers 41 | 42 |
| Reconnect | Confirm 42 or redeliver it idempotently, then send 43 | 43 |
| Line 82, token counts | Append usage at 44 referring to the original members | 44 after sync |

Given the same inputs and timestamps, position 44 must carry the same usage event even when all three lines arrive before the first network write. The server can acknowledge 42 independently of 43. A line-based filter would discard the second event from line 81.

## Event contracts

Persist the event type and schema version, stable event ID, source identity, timestamps, causation, canonical payload and permitted metadata. Preserve original record provenance for diagnostics, attachments and dispatch evidence. Keep `TranscriptIds` and its fixed vectors intact. Deduplicate by source and canonical ID. Use a source-scoped storage key to keep child IDs distinct in SQLite and preserve the canonical ID on the wire. A repeated ID with the same content adds no event. Compare before server enrichment and exclude delivery timestamps. Conflicting content requires reconciliation. Use stable, versioned derivations for newly introduced facts and pin them with vectors.

* The projection emits a durable `UsageApplied` fact with its targets, counts and existing usage identity. Preserve the anchor even when it is an echo. Exactly one target owns the charge. Keep the recorder's target type and tool-name hints in local state or derive them from the referenced events. Preserve cache creation counts in `usage.additional_counts`. Readers apply it once, regardless of whether their targets are already visible. Never also count embedded usage for the same attribution. Readers of older streams retain inline usage and legacy backfills.
* Record `AssistantToolCallsGenerated` without waiting for results, approval or accounting. A `ToolProgressReported` observation leaves the call open. Only `ToolResultReceived` settles it, with `outcome` and `origin` when known. Translate nonterminal harness updates to progress before a legacy adapter can flatten them into a final response. Join by unambiguous call ID within the same source and active ancestry and identify an occurrence by event ID and slot.
* Use `ToolResultAmended` for late execution or patch evidence about a result. Name the original result event ID and apply only the supplied outcome, top-level detail fields and extension blocks, once in source order. Other late observations such as turn timing need their own typed amendments. Retain the relevant correlations until the vendor closes them. Remove the dependency on `BeginBatch`, transport acknowledgement and whether the target happens to be in memory. Readers retain unresolved references until the target appears.
* Preserve titles, turn completion, question evidence, observed commits, repository changes and capture loss as typed facts or metadata on the event that owns them. A title-only input can produce a fact. A purely internal state change advances only the private checkpoint.
* Store attachment content durably with the originating event before reporting it recorded. The server verifies ownership and derives attachment IDs as it does today. Large payloads can be framed separately, with integrity verification and acknowledgement only after all required content is durable.
* Represent session start, resume and end as ordered observations of a particular run. The server validates these and owns the resulting lifecycle transitions.

The draft `kurrent-agents/schema/SCHEMA_v2.md` and shared 0.6.0 packages define these additions within schema v2. The recording protocol still requires separate negotiation. Existing strict ingress can reject newer fields, and a tolerant older reader can skip charges or corrections. Readers on both sides must agree on usage totals, amendment folding, turn boundaries and event order before writers switch. Replaying a local view never re-executes a tool, posts a hook or delivers a dispatch.

### Canonical tool operations

[Canonical tool use](2026-12-15-canonical-tool-use-design.md) defines the adapter rules, shared reader and [example histories](canonical-tool-use.examples.json). Use the typed `ToolCallInfo.invocation`, `ToolCallInfo.operations` and result `details` from the shared schema. Preserve call IDs, the native name, original redacted arguments and the recorded result. Keep vendor deviations in the specific call's extension map. Translate each harness at the existing projection boundary. A reader can use the portable fields without a vendor name table.

One assistant event can contain several calls. Each call can have several ordered operations. Keep the existing scalar ACP `tool_kind` for the whole call. A complete literal `cat a.cs` is a read via shell. For `cat a.cs | tee copy`, a recogniser that understands both stages can emit a read of `a.cs` followed by an edit with operation `write` on `copy`. The whole remains `execute`. An adapter that only recognises the first stage leaves the pipeline unexpanded. Never promote a first-match hint, script fragment or uncertain target to a read of the entire command.

Operation order reflects the request. It gives no guarantee of execution, success or order of completion. A repeated kind can describe distinct files. The call retains its approval scope and result. Neither calls nor operations multiply the charge attributed to their assistant event. An operation index selects a detail within that call. It never mints another call or changes the event ID. Count changes only from the result's `details.applied_changes` or a subsequent amendment. Show the exact invocation during approval regardless of the summary.

A source can repeat one invocation at different points in its lifecycle. For example, KAS can record approval and completion against one call ID with different timestamps. Persist the first canonical observation and enough state to recognise equivalent repeats before comparing immutable events. An equivalent repeat can advance the cursor without emitting a second call. Reconcile divergent arguments explicitly. Only a real result settles the call. Deduplicate turn-level usage independently.

### Live requests and the permanent audit

An authenticated control connection can serve an approval or elicitation while replication is behind. Bind the live run to its authorised session independently of transcript progress. Establish that binding before admitting a remote request, even if the recorded start is still queued. One handler persists `InterruptIssued` and the winning `InterruptResolved` to the root `AgentSession` as each occurs. Mirror a child decision to the originating `AgentSubsession` atomically with its root copy. Keep a delivery reference on `AgentRun` if needed. The session record must survive retirement of both `AgentRun` and `HostedAgentInput`.

Record the redacted proposal or questions, the effective edits or answers, the decision source, the authenticated responder when known and the times. Mark limited evidence. The server derives remote attribution from the caller who answered. A local or imported answer can have an unknown actor. Persist the decision before acknowledging it. Fence replies by run and request, accept one resolution and make delivery retries idempotent. Approval alone says nothing about the result of execution.

Match live and transcript observations by stable request identity within their originating session and agent. Preserve a mapping if the harness uses another ID. The interrupt pair can precede the call in the server stream. Use the explicit call reference when available and leave ambiguous evidence unlinked. An import or replication retry can fill historical gaps but cannot reopen a prompt, trigger a notification or settle a live request. Only the live broker knows whether a request remains actionable.

Server-authored decisions do not advance the recorder's position. An offline local view can show only evidence available on that machine. Reconstructing the permanent audit from the server's root session is a separate guarantee from replaying the local recording.

### Ending and resuming a run

Use the existing process incarnation to deduplicate competing end requests. On stop, persist the run ID, participating sources and each final input boundary. Emit end once all have committed through those boundaries. An unreadable tail stays visible as incomplete.

A resume opens a new run immediately. A source with a pending tail finishes the old range before processing its new range. Other sources can progress. Every late event retains the old run ID. An old end settles only that run and cannot close the current one.

## Replication

The daemon follows committed streams for the identity it serves. Where no daemon serves it, the watcher runs the same sender and leaves durable work for the next CLI invocation or watcher. A bounded hook can wake a sender and return. An idle machine with no kcap process will sync on its next run. A scan of stream heads against checkpoints at startup recovers lost wake-ups. A global subscription can discover work, but each recording owns its progress so one blocked stream cannot stall the others.

Delivery is at least once. The sender negotiates support for the event protocol independently of the format-1 batch flag. Open a SignalR stream with the recording ID, session identity, contract version and last known acknowledgement. Authenticate and authorise the destination on every connection. Send positions in increasing order with bounded in-flight data. Framing, compression and grouping are transport choices. Any connection can break between two events.

| Server receives | Required response |
| --- | --- |
| Next expected position | Validate and durably accept the event, then acknowledge the highest contiguous position |
| Already accepted position with matching identity and content | Return the durable acknowledgement without repeating effects |
| Gap | Return the next expected position and accept nothing beyond the gap |
| Conflicting identity or payload | Stop this stream and report a conflict |
| Deleted session or revoked access | Stop delivery and apply the deletion or access decision. Never recreate the session by replay. |

Persist the origin recording ID, position and event ID with the accepted event or an atomic durable receipt. Derive the acknowledgement from that durable record after a server restart. The server's stream can include server-generated events, so its revision cannot serve as this cursor. If an admitted import overlaps an existing canonical event, record the receipt without appending the fact twice. Downstream handlers use stable IDs for idempotency. A crash between append and reply must cost at most a retry.

Use the existing owner, visibility, deletion, event-type, attachment and stamp checks. The authenticated caller supplies the ingester identity. Server-only metadata and final dispatch credit remain server decisions. Reuse the current session admission path for imports. Refuse a second independent live writer for the same session until ownership has been reconciled. Bind each receipt to the authenticated owner, session and recording. A different installation starts with a distinct recording ID.

Save the server's confirmed position locally. On reconnect, compare it with the durable server receipt for that recording. If the server is behind, replay retained events only after verifying the same destination, ownership and absence of a deletion fence. A position beyond the local head or a mismatch of IDs at the common position can indicate a restored backup. Stop and reconcile before reusing any position.

The Codex `WatchAckCursor` and any hook that needs remote evidence advance only through fully acknowledged input ranges. Retain the private range mapping until those consumers have advanced. For consumers that require a remote line count, send a progress indication keyed by source, through-line and required position, including for empty ranges. The server confirms it only after that position is durable. Retry it independently and advance the hook's count only on confirmation. This line count can never suppress delivery of an event.

## What users see

`kcap status`, its JSON output, the desktop app and session-start notices read the same local recording and replication facts. Keep the two states separate. For example, during an outage a user might see the following.

```text
Recording locally     3 sessions
Waiting to sync       18 events in 2 sessions
Last successful sync  09:42
```

A brief outage needs no session interruption. On disconnect, timeout, 5xx or 401 keep recording and retry with backoff. Tell the user to sign in when credentials need repair. A definite protocol mismatch or server ingest switch blocks sync and names the remedy. Recheck on reconnect and periodically. A policy prohibiting capture takes precedence over local recording. A permanently rejected event stops sync for that stream at its position. Local capture continues and status shows the reason. Never describe a local commit as uploaded.

A full disk, unavailable SQLite engine, corrupt store or failed migration blocks **recording**. Keep the last safe cursor, identify the affected source, surface a persistent warning outside the failing store and retry when possible. Recover an unread tail from the vendor source if it still exists. Do not silently evict unsynced history or send raw input. Keep the PTY and unrelated sources responsive.

## Retention and deletion

The proposed default is to retain local history after sync until explicit deletion locally or on the server. Show the storage location and disk usage. Explain local retention before enabling it, including on upgrade. The spool's byte limits and 30-day reap do not apply. Store history, checkpoints, indexes and SQLite side files in the owner's protected directory. Apply the existing capture and redaction rules to every persisted value. Never write a second raw transcript.

* Permit offline replay of the active owner's own captured history while disconnected. Logging out stops new capture and replication for that identity and locks its local views. Reauthentication as the same identity reopens them. Changing profiles or destinations never redirects stored history.
* `kcap hide` changes server visibility. `kcap disable` sets a durable, content-free fence first, cancels capture and delivery without a final drain, and removes the local session, its children, attachments, derived views, checkpoints and pending transfers. Preserve the existing cross-daemon and in-flight warnings. An unreachable server leaves deletion unconfirmed. Keep the fence and allow the user to retry deletion. No import, late callback or restored queue may bypass it.
* On connection, periodically while online and before uploading after an outage, reconcile the owner's recording IDs with the server, including idle, fully synced sessions. Page this check independently of event delivery. Only an explicit deletion for the matching identity and recording triggers a local purge. An explicit revocation blocks reads and sync until resolved. An outage, missing response or expired credential implies neither. An offline machine learns about a deletion only when it reconnects.

Before recording a session, note its configuration directory in the shared daemons directory. `kcap disable` marks the session and deletes its history in every noted directory, so a stopped daemon under another `KCAP_CONFIG_DIR` keeps none. Record nothing while the note cannot be written, and name a noted directory that is missing.

Keep the permanent user disable marker separate from a per-run exclusion. Check the marker on startup and before each upload, including after restoring a database. Report interrupted cleanup and resume it on startup. Logical deletion does not promise forensic erasure of disk pages or backups.

## Compatibility and rollout

Deploy readers and server admission before enabling new writers. Exercise a new recording locally against a server without stream support. It must record, explain the wait and catch up automatically after upgrade. Never switch formats in response to a network failure.

Pin the recording mode per session across restart and handoff. Enable the stream path first for new sessions. Existing format-1 sessions, their pending hooks and spools finish under their original ordering and dedup rules. When the upgraded client encounters a legacy tail for a canonical vendor, reconstruct and deliver it through format 1. If reconstruction fails, retain the tail and report what is missing. Keep the old ingress available through that transition. Keep a mode marker outside the event store so compatible downgrade builds can leave unfamiliar streams alone. Fence legacy clients at server admission once a session adopts the stream protocol.

**Unknown session on this machine.** A missing mode marker does not prove that a session is new. Check exclusions, source bindings and legacy evidence first. If there is no known owner conflict or legacy spool, record locally even offline, with replication pending admission. Before accepting position zero the server atomically binds the recording to a new session or recognises the same binding. A deleted session stays deleted. For a legacy session or another live recording, keep the local copy separate and report a conflict. Do not merge two histories, replay a second start or send overlapping usage. Automatic adoption of existing remote histories is outside the first release.

Ordinary `kcap import` shares the local writer, exclusion checks and stable IDs. For a local session it resumes from the recorded source checkpoint or retries replication. Check known legacy sessions through their existing import flow. Preserve `--private` before any upload, the existing remote-success exit contract and the separate explicit capture-repair workflow. A dry run never changes durable history.

For migrated sessions retire the transcript spool, inline upload and replay deadlines, path-only catch-up notes and independent end posts. Keep unrelated hook delivery operational. Session control, permission decisions and live terminal output continue on their existing channels.

## Proof required before rollout

Use the full client test inputs for restart and retry tests. The reviewed excerpts in `kurrent-agents/schema/fixtures/histories/` make the intended event mapping readable across SDKs. They omit unrelated records and cannot serve as complete input files.

* In the [Codex rollout](../../../test/Capacitor.Models.Transcripts.Tests.Unit/Harness/Codex/Fixtures/codex-parity.jsonl), stop after `web_search_end` for `ws_1`. Restore the ID across intervening records and the test batch marker. Interrupt delivery between the call and result from the later ID-less search. Run the same input with the marker removed.
* In the [Claude transcript](../../../test/Capacitor.Models.Transcripts.Tests.Unit/Harness/Claude/Fixtures/claude-parity.jsonl), restart before the repeated counters. In the [OpenCode turn](../../../test/Capacitor.Models.Transcripts.Tests.Unit/Harness/OpenCode/Fixtures/v2-tool-turn.jsonl), retry each event produced by a single message. Compare the charges with uninterrupted recording. The Claude excerpt covers lines 1–3 and charges 20 tokens each for lines 1 and 2. The full transcript also charges 20 for line 5. These records have distinct IDs and no common response ID. Skip the invalid UUID on line 9. After restart or redelivery, expect 40 tokens for the excerpt and 60 for the full transcript.
* For the hosted Antigravity adapter, reopen the [trajectory](../../../test/Capacitor.Cli.Daemon.Tests.Unit/Harness/Antigravity/Engine/Fixtures/resume-trajectory.json) and apply the [snapshot](../../../test/Capacitor.Cli.Daemon.Tests.Unit/Harness/Antigravity/Engine/Fixtures/resume-snapshot.jsonl). Step 13 repeats the text at step 10. Keep both occurrences and count only new usage on resume. This checks hosted replay independently of the first three transcript vendors.

* Compare an uninterrupted recording with one interrupted at every input and commit boundary. Vary transaction size and network framing. Compare IDs, source order, causality, calls, usage, amendments, titles, timestamps, stamps and lifecycle in both read models. Include zero-event lines, repeated imports and root and child events.
* Compare native and shell reads, a mixed pipeline, a command with uncertain effects, and a failed multi-file patch with one confirmed write. Check original arguments, operation order, call count, outcome and actual changes after replay. Older readers must still see one shell invocation for the pipeline.
* Block transcript replication, issue and answer a child approval with edited arguments, then resume replication and redeliver both observations. Repeat with a declined request that never yields a call and an elicitation answered locally. Rebuild the audit from the root session alone without runtime or hosted input records. Verify one outcome per request, no invented actor, no replayed notification and no second execution. Include the child streams when rebuilding the full conversation.
* Resume a 200 MB transcript with a valid checkpoint while offline. Instrument bytes read and prove no prefix scan by the projector or auxiliary consumers. Delete the vendor file after recording and rebuild the conversation and sync from SQLite alone.
* Kill the writer before and after commit, hand off between daemon and watcher, race a stale claim and import, and restart the server after append but before reply. Test duplicate positions, gaps, conflicts, overlapping recordings and an old server upgraded with an offline backlog.
* Exercise redaction deadlines, disk exhaustion, missing libraries, corrupt checkpoints, file moves and rewrites, account changes and deletion during an in-flight send. A failure confined to one stream must leave unrelated sessions able to progress. Inspect history, private state and side files for unredacted test secrets.
* Prove the chosen Eventuous adapter supports atomic progress, expected versions, pruning private state, session deletion and NativeAOT. Publish and run both binaries on every supported platform, including an offline first start. Both binaries use system SQLite on macOS and ship the native engine beside them elsewhere, so neither ever downloads one. Verify provider selection, signing, crash durability, concurrent writers and no IL2026 or IL3050 warnings.

## Decisions for review and implementation choices

The choice of one stream per session, the retention policy, account scoping, CLI wake-up behaviour and compatibility rules are proposals for review.

Choose stream names, snapshot intervals, transaction sizes, retry timing and transport framing after measuring restart time, contention and disk growth. If the packaged provider cannot meet the transaction or native loading requirements, use a narrow SQLite adapter behind the same recording contract. Never split the local commit into an append followed by an independent cursor write.
