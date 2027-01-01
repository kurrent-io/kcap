# Carry usage on the events it charges

**Status** · Proposed for review, 29 December 2026. Part of [kurrent-io/kcap#3647](https://github.com/kurrent-io/kcap/issues/3647). Covers how the recorder sends the fact projections' usage, and server admission of `UsageApplied`. With it, the server needs no recording-mode pin.

[Canonical tool use](2026-12-15-canonical-tool-use-design.md) · [Local recording and replication](2026-12-15-local-session-history-design.md) · [Settled tool results](2026-12-29-settled-tool-results-design.md)

## The problem

The fact projections charge usage with `UsageApplied`, an event that names the events it charges. Format 1 carries
usage on the events themselves: inline `$usage`, with one event charged and any others marked as echoes, and a
`CodexUsageBackfilled` when the usage comes after its events went out. The server's folds read all three, and take a
`UsageApplied` as they take a backfill.

The two kinds charge a response at different points. Format 1 charges a Claude response inline on its first line; the
Claude fact projection charges it when the response closes, a median of 9 s later. A session that changes writer
between the two charges the response twice, or, the other way round, not at all. A session changes writer when a
source falls back to raw, when another CLI version re-imports it, or when the switch goes off and on again. Keeping the
kinds apart would take a recording-mode pin on each stream, enforced in admission and in every fold.

If the fact projections charge a response where its usage is first known, as format 1 does, and the recorder sends
their usage in format 1's carriers, a stream holds one kind whoever wrote it, and a pin has nothing to keep apart.

## What the transcripts show

kcap's own projections over the transcripts on one machine, Claude's since 15 December 2026:

| Vendor | When a response's usage is known |
| -- | -- |
| Claude | On every line of the response. In 63,654 responses written over several lines, every line carried the same usage. |
| Kiro | On the line of the turn's last reply, where the recorder copies the turn's tokens |
| OpenCode | When the message completes. No transcripts to measure. |
| Codex | After the response's tools have run: a median of 3.5 s and 5 lines after the first event it charges, at most 4.4 minutes. Tool results come between in 88% of responses. |

Format 1 gets two things wrong for Claude, and the fact projection gets neither:

- **It charges some responses twice.** Its echo check compares a record's usage with the record before it, and a user
  record in between resets the check, so a response whose lines straddle a tool result is charged again. Over 524
  Claude transcripts, 2,999 of 88,040 responses (3.4%) were charged more than once, adding 3.6% to input and
  cache-read tokens and 4.2% to output tokens. The fact projection groups a response by its message id.
- **It stamps one event per response.** A tool call on a later line carries no usage, so a reader that attributes
  tokens to a call, such as per-skill measurement, gets nothing for it.

This is a snapshot, not an invariant: a later Claude Code could write counts that change from one line of a response to
the next.

## Design

### 1. The recorder stamps the fact projections' usage on its events

- The fact projections keep emitting `UsageApplied`, and the batch assembler turns each into format-1 carriers, as it
  does for Codex now. The recorder sends no `UsageApplied`.
- **Every target carries the usage:** the one that owns the charge as charged, every other as an echo. Readers that
  total usage skip echoes, as now. A reader that attributes tokens to a call reads them from the call's stamp, or from
  the backfill that names the call.
- **A target from the usage's own record** gets it as an inline stamp. **A target from an earlier record** gets it
  through a `CodexUsageBackfilled` under the usage's own id, which names the target with its type, tool name and echo
  flag.
- **By record, never by delivery.** Format 1 decides by what the server has acknowledged, so a live Codex session sends
  a backfill where its import stamps inline. Deciding by record makes live recording and an import send the same
  events, as the settled-results hold does. It is also what the local recording design asks for: the usage at its own
  position, naming the events it charges.

### 2. Each projection charges where its usage is known

- **Claude** charges a response on its first line and stamps every event of it: the first event of the first line as
  charged, and every other one, on that line and on later lines of the same message id, as an echo, whatever comes
  between. It stops waiting for the response to close, which gains nothing while every line carries the same usage. A
  record with no message id still charges itself.
- **Codex** charges `token_count` as now. Its targets always come from earlier records, so its usage always goes in a
  backfill, live and on import.
- **Kiro and OpenCode** charge as now. A Kiro target is on the usage's own line. An OpenCode message's first event can
  come from an earlier record than its completion, and is then charged by a backfill.

If Claude Code starts writing counts that change between a response's lines, charging on the first line undercounts.
The projection would then hold the charge until the response closes and send it as a backfill.

### 3. The server refuses `UsageApplied`

Once tool facts are on, admission refuses a batch holding a `UsageApplied`, with a reason of its own, as it does one
holding a `ToolResultAmended`. The readers stay as they are: the folds' handling of `UsageApplied`,
`UsageCharges.OnTheirEvents` and the usage checks of `ToolFactLedger` stay correct for data written while the switch was
on in a test deployment.

### 4. No recording-mode pin

With usage carried the same way in both modes and no correction sent in either, what only tool facts send is typed
fields on ordinary events and `ToolProgressReported`, which a reader takes as it finds them. A stream written partly in
each mode charges no response twice across the change, because the second writer rebuilds its projection from the
transcript before it. The server needs no pin, no admission by mode and no fold keyed on mode.

Two things stay, both in the CLI:

- **Negotiation.** The capability answer says whether the server takes tool facts, which it does only while
  `Ingest:ToolFactsEnabled` is on, and the CLI sends them only then. The canonical format stays 1.
- **A source keeps its mode.** A source keeps the mode it started in, saved with its cursor. A tool-facts source never
  falls back to raw: on a refusal or an outage it holds its lines and retries, and the app says so. Rebuilt in format 1
  from the server's last line, it would lose a Codex result still held past its line, because format 1 emits that
  result at its own line, which the server has taken. This keeps the canonical tool-use design's "pin the recording
  mode per session" and "stay in the chosen mode", on the client only.

An older CLI that re-imports a session while one of its results is held loses that result the same way.

## Open decisions

1. **Where a late usage goes.** By record, as section 1 says, or by acknowledgement, as format 1 does. By
   acknowledgement, a Codex import is stamped inline, which readers of inline usage only, such as
   `SessionStepsProjector`, count; they already miss live Codex usage. Recommended: by record.
2. **Which Claude events carry usage.** Every event of a response, or only its first, as in format 1. Every event adds
   an echo stamp to each tool call and later block. Only the first leaves a call on a later line without its response's
   tokens. Recommended: every event.

## Delivery

1. CLI: the assembler places the fact projections' usage by record; `ClaudeFacts` charges on the first line and names
   every event of the response; a source keeps its mode with its cursor and holds instead of falling back to raw.
2. Server: the capability answer says whether tool facts are taken, and admission refuses `UsageApplied` with tool facts
   on.

`Ingest:ToolFactsEnabled` stays off until these land, together with the [settled tool results](2026-12-29-settled-tool-results-design.md).

## Not in scope

- Format 1's own Claude double charge. The recording projections stay as they are, because a session already stored is
  never projected again; what format 1 sends for new sessions is a separate change.
- Local history records `UsageApplied` as an event (`HistoryFacts`). Replicating it is
  [kurrent-io/kcap#3511](https://github.com/kurrent-io/kcap/issues/3511); what it sends must follow section 3. Placed by
  record, a usage becomes stamps and a backfill from the events alone, so the replicator can convert it.
- Removing the raw route or format 1's raw fallback.

## Tests this needs

- A Claude response over three lines with a tool result before the third is charged once, on its first event, and
  every other event of it carries an echo.
- A Codex response is charged by a backfill naming its items, the same live in two batches and as one import.
- An OpenCode message whose first event came from an earlier record is charged by a backfill.
- A tool-facts source the server refuses holds its lines and sends no raw line.
- Server: a batch with a `UsageApplied` is refused with tool facts on.
- Server: a stream written in format 1 and then in tool facts charges each response once in every fold.
