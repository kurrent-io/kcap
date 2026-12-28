# Drop session access levels from the CLI, desktop app and MCP servers

Linear AI-6567, CLI side. The server half is kcap-server's
`docs/superpowers/specs/2026-12-08-ai6567-remove-detail-levels-design.md`.

## Why

The kcap server no longer has session detail levels (Full / Activity / Overview). Every viewer who can see a session
sees all of it, and a session they cannot see is refused as before. On the wire:

- `access_level` on `GET /api/repos/{hash}/sessions` rows is always `"full"`. The server keeps sending it only because
  released CLIs declare it required.
- `detail_level` is gone from `GET /api/sessions/{id}/summary`.
- `DELETE /api/sessions/{id}/visibility` is gone, and `PUT /visibility` requires a `visibility`. Nothing here calls
  either way of returning to the default audience.

What this repo still does with a level is dead against a current server: it hides affordances that can never be hidden
again, and tells users and agents about blanks that never come. It all goes.

## Decisions

**D1. Both `RepoSessionDto`s drop `AccessLevel`.** `Capacitor.Remote.Models.RepoSessionDto` (desktop app, Client) and
`Capacitor.Cli.Core.Models.RepoSessionDto` (`kcap sessions`, the MCP list). Both are only deserialized from the server,
and nothing persists them or relays them between components, so an `access_level` an older or current server still
sends is ignored. `SessionSummaryDto.DetailLevel` goes the same way. The server can drop `access_level` once CLIs older
than this change have aged out; that is a separate server change.

**D2. Every gate on the level goes, and the server decides.** Each gated affordance takes the path a pinned row (which
never carries a level) already takes today:

| Where | Today below `"full"` | After |
|---|---|---|
| `RemoteSessionViewModel` row apply | releases the chat lease, `Access = Denied` | acquires the lease; a refusal lands in `Denied` as for any row |
| `RemoteSessionViewModel.AccessNote` | "Shared with you at {level} access only · open it in web" | the generic `Denied` note |
| `RemoteSessionViewModel.CanCopyTranscript` | not offered | offered |
| `HandoffComposerViewModel.EvaluateAsync` | disabled, `NeedsFullAccess` | the hand-off context read decides; an unavailable read is `ContextUnavailable` |
| `SessionMergeState` kept checkout | not attached to the row (nor to a pinned one) | attached, pinned rows included |
| `SessionFactText.SessionSharing` | "{audience} · Activity" | "{audience}" |

`NeedsFullAccess`, `FullAccess`, `AgentRow.AccessLevel`, the merge-source `Access` member and the snapshot's level go
with them.

**D3. Text stops mentioning levels.** `help-sessions.txt` (the ACCESS sentences and "full-access rows only" on
`--touching`), the `kcap sessions` footer, the `list_turns` and `list_repo_sessions` MCP descriptions (the
`access_level` field, "below full access … blank", "list_turns works at activity and above"), and comments that say
"withheld below full access". `RepoSessionPullRequests.Withheld` keeps its name and behaviour: a row without
`pull_requests` is still not a listing of none.

**D4. `kcap sessions` loses its ACCESS column**: every row would say `full`. Its `--json` output and the MCP
`list_repo_sessions` rows are the server's body, so they keep `access_level` until the server drops it.

**D5. Out of scope.** `AgentViewerAccess.ViewOnlyReason` ("needs Full access from its owner") is about a hosted agent's
privileges, which the server keeps. The Codex sandbox's "Full access" is unrelated. Specs under `docs/superpowers/`
stay as the record of their changes.

## Older servers

The CLI's recommended version is capped at the tenant's server version, but a newer CLI can still meet a server from
before the levels went. Against one, on a session shared below Full: the desktop offers a chat lease, Copy transcript
and hand-off, and attaches a kept checkout, and the server refuses or blanks what it withholds; the sharing text loses
its "· Activity". Nothing crashes: the fields it blanks are already nullable here. The refused lease reads "You no longer have access",
an ended session re-reads its hand-off context every 30 s while open, and a level raised to Full shows only once the
session is reopened. Accepted: it heals when the server updates, and only internal tenants ever stored a level below
Full.

## Tests

Rows built with `AccessLevel = "full"` lose the initializer. Pins of a below-full behaviour are deleted where they
pinned only that, or reshaped to the "server decides" path:

- `RepoSessionsModelsTests`: one row still carries `access_level` and deserializes.
- `HandoffComposerViewModelTests`: an unavailable context read disables hand-off with `ContextUnavailable`.
- `RemoteSessionViewModelTests`: a shared server row acquires its chat lease, and a refused lease shows the `Denied`
  note.
- `SessionFactTextTests`: the sharing text is the audience alone.
