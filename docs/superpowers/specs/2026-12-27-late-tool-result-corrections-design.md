# Late tool-result corrections in readers that fold one event at a time

**Status** · Proposed for review, 27 December 2026. Part of [kurrent-io/kcap#3647](https://github.com/kurrent-io/kcap/issues/3647). Covers the kcap-server readers that are not yet correct when a correction arrives after its result.

[Canonical tool use](2026-12-15-canonical-tool-use-design.md) · [Recording-mode pin](2026-12-27-recording-mode-pin-design.md)

## The problem

A typed `ToolResultReceived` can be corrected by a later `ToolResultAmended` naming it by event id. Today only Codex
writes corrections, and they nearly always carry an outcome: an exec result recorded `Unknown` becomes `Succeeded`,
`Failed` or `Denied` when the command's end arrives. The server must not rely on that, because the schema leaves the
outcome optional on both events.

Readers that hold a whole list of events already read results corrected (`CorrectedToolResults.In`): the chat, the eval
pre-screen, `SessionStats.Compute`, and anything that goes through `GetSessionAsync`. The readers below fold one event
at a time and never revisit a result:

| Reader | What a correction changes there | Stored under |
| -- | -- | -- |
| Evidence index | `result_status` of the call row | `evidence_calls` (stream, revision, ordinal), `result_revision` |
| Steps | `is_error` | `session_steps` by (session, agent, call_id) |
| Collisions | claim or not; nudges already sent | `pending_write_calls` consumed on the result |
| Reviews | transcript speaker, patch files, test-run outcome | `session_transcript` by revision; patch files and test runs by call_id |
| Memory ops | `is_error` | `session_memory_ops` by call_id, `is_error IS NULL` guard |
| Skill usage | `is_error` (only ever set true) | `skill_invocations` by call_id |
| Live tool error counts | `stats_json` counters, `session_tool_usage.errors` | increments; tool name evicted from the call-id map on the result |
| Turn cards | the card's tool errors and files, so `ComputeFromTurns` | `SessionTurns-*` streams, one card per turn and generation |

A correction names an event id only. It carries no call id and no revision. Recomputing a verdict in general needs the
result as all its corrections leave it, not the correction alone, because the outcome is optional and
`ToolResultCorrection.Apply` drops details that the outcome contradicts.

## What already reads corrections

A correction recorded before its result rides on the result's `$earlier_corrections` stamp, and every per-event
projector reads a result through `CorrectedToolResults.WithEarlier`. Two readers work at read time and see late
corrections as well: the Changes reader walks the stream again with all its corrections applied, and the evidence entry
mapper applies earlier corrections plus those inside its revision window. Both landed in kcap-server#3808.

The stamp is not guaranteed: ingest leaves it off when it would push the result past the append limit. Such a result
reads as recorded, the same as before the stamp existed.

## Proposal: ingest says what a correction leaves

The ingest ledger (`ToolFactLedger`) already applies each admitted correction to the result it holds, kept without its
body. When it admits a correction, the writer stamps three things on it, as it stamps earlier corrections:

- the target's call id, and its revision when the ledger knows it;
- the result as it stood before this correction: typed fields only, no body;
- the result as this correction leaves it, in the same shape.

A reader then needs only the correction. It recomputes its verdict on the "after" state, and where it counts, on the
"before" state too:

- **Rows** (steps, memory ops, skill usage, review test runs and patch files): an absolute `SET` by call id from the
  "after" verdict, so a replay writes the same value.
- **Counters** (stats, tool usage): a delta, "after" minus "before", guarded by position as the rows are. The stamp
  also carries the call's tool name, because the projector has evicted it by then.

Bodies never change, and for a typed result a verdict comes from its outcome first. A predicate that reads the body,
such as the rejection text markers, is evaluated on the recorded body at result time. It stands unless the outcome
changes it.

Costs:

- The ledger holds each typed result's facts per stream, which it already does, plus a revision.
- Stamps are bounded by `ToolBudget`, as facts are. A correction whose stamp would push it past the append limit is
  written without it, and readers keep their result-time value, the same rule the earlier-corrections stamp follows.

Alternative considered: each projector stores the result event id and the typed fields on its own rows, and recomputes
on a correction. That means about six table changes and rebuilds, and the same "before" state kept in six places.

## Open decisions

1. **Mechanism.** Ingest stamps the before and after state on the correction, or each projector keeps what it needs.
   Recommended: the ingest stamp.
2. **Collisions.** A result consumes its pending write either way, and nudges go out at once. Recommended: keep the
   claim as the result first decided it, with earlier corrections applied. Un-claiming after a nudge, or keeping
   pending rows alive for a correction, buys little for an advisory claim.
3. **Turn cards already stored.** Either:
   - **(a)** a correction to an earlier turn's result rides on the next card as a late correction, the way `LateUsage`
     carries late charges, and `ComputeFromTurns` adds its delta. This is cheap, but the earlier card itself stays
     stale for the turn APIs and evidence turn pages.
   - **(b)** the reactor rewrites the affected card through a new generation, as `TurnStreamReconciler` does for ended
     sessions. Every view is then right, at the cost of a generation per late correction.

   Late corrections are rare: an exec end usually lands before the turn closes, and that case already works.
   Recommended: (b).
4. **Evidence index and cutoffs.** An in-place status update would show a later correction to an inventory read whose
   cutoff precedes it. Recommended: store the correction's revision with the corrected status and serve it only when
   the cutoff covers it.

## Delivery

1. The ingest stamp, then the row projectors: steps, memory ops, skill usage, reviews.
2. Live counters and turn cards, so `ComputeFromTurns` is right.
3. Evidence index.

Collisions keep what kcap-server#3808 gave them, unless decision 2 goes the other way. `Ingest:ToolFactsEnabled` stays
off until all three land, together with the [recording-mode pin](2026-12-27-recording-mode-pin-design.md).
