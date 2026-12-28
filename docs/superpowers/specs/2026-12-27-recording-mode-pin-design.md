# Pin each session's recording mode

**Status** · Proposed for review, 27 December 2026. Part of [kurrent-io/kcap#3647](https://github.com/kurrent-io/kcap/issues/3647). Covers the canonical batch route as it exists today: server admission and folds, and the CLI's choice of mode.

[Canonical tool use](2026-12-15-canonical-tool-use-design.md) · [Local recording and replication](2026-12-15-local-session-history-design.md) · [Late tool-result corrections](2026-12-27-late-tool-result-corrections-design.md)

## Problem

A transcript stream can carry usage in two ways:

- **Format 1:** inline `$usage` on assistant events, plus vendor backfill events (`CodexUsageBackfilled`, and the Copilot, Antigravity, Kiro and Muse ones).
- **Tool facts:** `UsageApplied` events that name the events they charge.

The server's per-event folds count every carrier they meet: `SessionSummaryFold`, `AgentSummaryFold` and the `SessionProjector` handlers. If one stream holds both kinds for the same response, those folds charge it twice.

The ingest guard (`ToolFactLedger`) only partly prevents this:

- It runs only on a batch that may carry facts. A later format-1 or raw batch that delivers inline usage after a `UsageApplied` goes unchecked.
- It checks one target at a time. Inline usage on a sibling event of the same response passes.
- It tracks Codex backfills only.

A stream gets mixed when a session changes writer mid-way:

- a source that falls back to raw after a refusal, which `RecorderCanonicalRoute` does;
- a re-import by another CLI version;
- the switch being turned off and on again.

The canonical tool-use design already asks for this: pin the recording mode per session, negotiate it separately from format 1, and stay in the chosen mode during an outage. The local recording design asks the same of its stream protocol, with a mode marker kept outside the event store. That protocol belongs to [kurrent-io/kcap#3511](https://github.com/kurrent-io/kcap/issues/3511); this design pins the mode on the batch route that runs now.

## Design

### 1. A batch says its mode

- The canonical batch envelope gains an optional `recording_mode`, which is either `"format_1"` or `"tool_facts"`. Leaving it out means `format_1`, so every current client is unchanged.
- `Format` stays 1, because new event types never bump it.
- The mode is declared rather than read from the content. A tool-facts batch may hold no fact at all, for example a batch of user messages only, and the first batch is the one that sets the pin.

### 2. The server pins a stream to the mode of its first transcript line

- **Where the pin lives:** the first transcript event the server appends to a stream carries `$recording_mode: tool_facts` when its batch declared tool facts. A transcript event is one with a line number. A stream whose first transcript event has no such stamp is `format_1`.
  - Hook events share the root stream and come before any transcript line, so the pin cannot be the stream's first event.
- **Existing streams:** every stream stored before the switch is turned on reads as `format_1`. Nothing is migrated or rewritten.
- **Granularity:** the pin is per stream: the root and each subagent lane. A stream is the unit the server appends, folds and checks. The CLI picks one mode per session for all its sources, so in practice a session's lanes agree.
- **Cache:** ingest caches each stream's pin beside its seen-id set and restores it the same way, by reading forward to the stream's first transcript event once per process.
- **No new event type** and no schema change: the stamp is server metadata, like `$lineNumber` and `$ingester_user_id`.

### 3. Admission keeps a stream in its mode

These checks run under the per-stream batch gate (`SessionWriter`) before the append:

- **A batch of the other mode** is refused with a new reason, `recording_mode`. The refusal body names the stream's pinned mode, and the batch is refused whole.
- **A tool-facts stream refuses:**
  - inline `$usage` metadata;
  - vendor backfill event types;
  - raw lines on the raw route, because the server's raw normalizer writes inline usage.
- **A format-1 stream** refuses `UsageApplied`, `ToolResultAmended` and `ToolProgressReported`, and fact fields on ordinary events. That is what the switch refuses while it is off; this makes it per stream once the switch is on.
- **The ledger's checks still run** for tool-facts streams. The pin narrows what they need to catch, because inline usage can no longer arrive.

### 4. Charging follows the pin, so a mixed stream still charges once

Admission keeps new streams pure, but a stream mixed by a race between two server processes, or by data written while the switch was on in a test deployment, must still not double count. So every fold that charges usage reads the stream's pin from its first transcript event:

- **tool_facts:** count only `UsageApplied`. Ignore inline `$usage` and every vendor backfill.
- **format_1:** ignore `UsageApplied`.

This applies to `SessionSummaryFold`, `AgentSummaryFold`, the `SessionProjector` usage handlers, and readers that hold the events through `UsageCharges.OnTheirEvents` (`SessionStatsCalculator`, the chat builders). A replay gives the same totals, because the pin comes from the stream itself.

`SessionStepsProjector` reads inline usage only. In a tool-facts stream it would count nothing, so it must read `UsageApplied` too.

### 5. The CLI stays in the session's mode

- **Choosing a mode:** a new source starts in tool facts only when the CLI release sends tool facts for that vendor and the server advertises them (section 6). Otherwise it starts in format 1.
- **Fixing it:** the mode is part of the source's state, kept with its cursor. Once a batch of the source is acknowledged, the mode never changes.
- **Adopting the server's pin:** if the server refuses with `recording_mode` before anything of the source was acknowledged, the CLI adopts the pinned mode. It re-projects its held lines in that mode, which is safe because the refusal took nothing.
- **Outage or refusal:** a tool-facts source never falls back to raw. It holds its lines and retries, and the app says so, because canonical never degrades to raw. The raw fallback that format-1 sources have is left as it is.
- **Re-import:** the server's `last-line` answer also returns the stream's pinned mode. A partial import resumes in that mode. A CLI that cannot produce that mode stops and says why, rather than sending the other one.

### 6. Negotiation and rollout

- **Capability answer:** it gains `recording_modes`. `tool_facts` is listed only while `Ingest:ToolFactsEnabled` is on. `canonical_format` stays 1, so an older CLI sees no change.
- **Turning the switch off** after tool-facts streams exist does not move them to format 1. Their sources hold until it is back on, and new sources start in format 1. The hooks contract already says a server that cannot read these events must not run on a database that has them.
- **Order:**
  1. Server: pin, admission and fold changes, with the switch still off. Nothing changes for format-1 streams.
  2. CLI: the envelope field, mode in the source state, hold instead of raw for tool facts, and the mode in the re-import answer.
  3. Turn the switch on for a pilot tenant only after every reader in kurrent-io/kcap#3647 has merged.

## Open decisions

1. **Pin per stream or per session.** Recommended: per stream, because that is what the server appends and folds. Per session would mean reading the root's pin before taking a lane's first batch, across streams. The canonical tool-use and local recording designs say "per session"; a session's lanes agree in practice, since the CLI chooses once per session.
2. **Pin form.** Recommended: a metadata stamp on the first transcript event, with no schema change and no new event type for readers. The alternative is a server-owned marker event. That is easier to find, but every reader that checks it handles each event type would need it added, the pre-screen's coverage test among them. Neither is the marker outside the event store that the local recording design asks for; that one belongs to its stream protocol.
3. **Folds key on the pin as well as admission.** Recommended: yes. Admission alone leaves a race across server processes, because the batch gate is per process, and leaves no answer for streams already mixed in test data.
4. **Cross-process race.** Is a session's ingest ever served by two server processes at once? If it is, two first batches of different modes could both pass the check. The folds keep the totals right, but the stream would still hold both. Closing that too means appending the first transcript event with an expected revision instead of `Any`.

## Not in scope

- SQLite storage, replication and the live control lane, which belong to kurrent-io/kcap#3511. This design only names the field the source state carries.
- Removing the raw route or the format-1 raw fallback.
- Delivering `UsageApplied` itself. The assembler keeps turning it into stamps and backfills for format-1 sources.

## Tests this needs

- **Server:** a tool-facts first batch pins the stream, and a later format-1 or raw batch is refused with the pinned mode. The reverse holds too.
- **Server:** a stream holding both kinds charges each response once in every fold, and the same after a replay.
- **Server:** a stream whose hook events come before its first transcript line pins on that line.
- **CLI:** a refusal before the first acknowledgement adopts the pinned mode. After it, the source holds.
- **CLI:** a tool-facts source never sends raw lines, and a partial re-import resumes in the stream's mode.
