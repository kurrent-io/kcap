# Settle a tool result before the recorder sends it

**Status** · Proposed for review, 29 December 2026. Part of [kurrent-io/kcap#3647](https://github.com/kurrent-io/kcap/issues/3647). Covers the Codex fact projection and server admission of `ToolResultAmended`.

[Canonical tool use](2026-12-15-canonical-tool-use-design.md) · [Usage on its events](2026-12-29-usage-on-its-events-design.md)

## The problem

A typed `ToolResultReceived` can be corrected by a later `ToolResultAmended` naming it by event id. Readers that hold a
whole list of events apply corrections (`CorrectedToolResults.In`): the chat, the eval pre-screen, the session stats.
Readers that fold one event at a time have already written the result's row by the time a correction comes: the
evidence index, steps, collisions, reviews, memory ops, skill usage, live tool error counts and turn cards. Making
each of them right needs an ingest stamp that says what the correction leaves, plus a change and a rebuild in every one
of those readers.

Only the Codex fact projection (`CodexFacts`) writes corrections. It writes one when a record of how a call ended
(`exec_command_end`, `patch_apply_end`, or an `item_completed` naming the call) comes after the call's output, and when
an output written before its call learns its tool once the call arrives. Hosted Codex writes a result only when an item
completes, so it never corrects one.

## What Codex rollouts show

`CodexFacts` run over 158 Codex rollouts recorded on one machine between August and December 2026:

| | Count |
| -- | -- |
| Tool results | 18,026 |
| Outcome `unknown` | 274 (1.5%) |
| Corrections written | 0 |

- No rollout holds an `exec_command_end` or a `patch_apply_end`. The only completion records that name a call (101
  file changes) come before its output and complete the result.
- Most `unknown` results are code-mode `exec` scripts still running when their call returned. Their end is a later
  `wait` call's own result, not a correction of theirs. It came a median of 14 s after the `exec` result, at most about
  10 minutes, and in the same turn for all 117 that ended.

This is a snapshot, not an invariant: another Codex version or configuration can write a call's end after its output.

## Design

### 1. The projection holds a result its end can still follow

- **What is held:** a result whose outcome is `unknown`, of a call that an end record can be about: a command or a
  patch. An output written before its call is held too, until the call tells its tool.
- **What is not held:** a result that has an outcome, which goes out at once as now, and the result of a code-mode
  `exec` or `wait`, which no end record is about.
- **Until:** the end record about it, the record that ends its turn (`task_complete`, `turn_aborted`), the start of a
  later turn, or the end of the source. The projection then emits one `ToolResultReceived` with everything known,
  as it does now for an end that comes before its output.
- **A position, never a time.** Live recording and an import read the same lines and must emit the same events, because
  event ids are a persistence contract and the server dedups by them. With a timeout, an end landing after it would
  give a correction live and a merged result on import.
- **Order:** the held result keeps its own id and timestamp, and lands later in the stream than its line. Readers pair
  a result with its call by call id, not by position, and the turn bound keeps it in its turn.
- **Line:** it goes out under the line of the record that releases it. The server drops an event whose line is at or
  below one it has already taken, and the held result's own line has usually gone out by then.
- **Restart:** a held result is part of the projection's saved state, so a restarted recorder still holds it.

An end record that comes after the bound is dropped from the facts. For a result that already has an outcome, that
loses only an exit code and a duration, and a command's output header states the exit code, usually with its wall
time. The format-1 batch assembler follows the same rule for an amendment whose target went out in an earlier batch.

### 2. Nothing the recorder sends corrects a result

`CodexFacts` emits no `ToolResultAmended`: what it would have amended, it merges into the held result. The canonical
tool-use design's "a later `ToolResultAmended` targets the original result event ID", and its "amend it if the order
reverses", change to match: an observation after a result is merged before the result is recorded, within its turn.
The published schema keeps the event; kcap stops sending it.

### 3. The server refuses a correction

Once tool facts are on, admission refuses a batch holding a `ToolResultAmended`, with a reason of its own. No released
CLI sends one: the fact projections are not on any route that posts to a server.

The readers stay as they are, and a result they fold once is final. kcap-server#3808's reading of corrections recorded
before their result, and the readers that apply `CorrectedToolResults`, stay correct for data written while the switch
was on in a test deployment.

## Open decisions

1. **What to hold.** Only `unknown` results that an end can follow, or every command and patch result, so that a late
   exit code and duration merge too. The second holds most command results until their turn ends, for end records no
   observed rollout has. Recommended: the first.
2. **The bound.** The end of the turn, or a fixed number of later records. Both are positions; a record count holds for
   less time but has no data to size it, and the turn is what turn cards and per-turn readers group by. Recommended:
   the turn.

## Delivery

1. CLI: the hold in `CodexFacts`, in its saved state, with no `ToolResultAmended` emitted.
2. Server: admission refuses `ToolResultAmended` with tool facts on.

The ingest stamp and the reader changes for late corrections are not needed. `Ingest:ToolFactsEnabled` stays off until
both land, together with [usage on its events](2026-12-29-usage-on-its-events-design.md).

## Not in scope

- Local history records the recording projection's exec and patch amendments as `ToolResultAmended` (`HistoryFacts`),
  because it commits an event once. Replicating that history is [kurrent-io/kcap#3511](https://github.com/kurrent-io/kcap/issues/3511);
  what it sends must follow section 3.

## Tests this needs

- A rollout with an end record after a command's `unknown` output emits one result with the end's outcome, and no
  correction, live in two batches and as one import.
- An end record after the turn's end leaves the result as it was held and emits nothing.
- A recorder restarted while a result is held emits it once, settled.
- An output before its call is held until the call, then emitted with the tool's outcome.
- Server: a batch with a `ToolResultAmended` is refused with tool facts on.
