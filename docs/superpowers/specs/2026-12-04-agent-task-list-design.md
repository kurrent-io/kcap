# Claude Desktop's task list in the desktop app, apart from kcap plans

## Intent

Agents keep a short list of what they are doing right now. Claude Desktop does it with a tool of its
own (`mcp__ccd_turn__update_plan`), so the list is visible only in that app and in the transcript
file. Show it in the kcap desktop app, and keep it out of kcap plans, which are for mid- to
long-horizon work.

## Goals

- A card above the composer shows the session's current task list, with the plan's status marks.
- Only Claude Desktop's list feeds it.
- The leftovers of `TaskCreate`/`TaskUpdate`, `TodoWrite` and Codex `update_plan` support are
  removed, as the server already did (kcap-server #3414). Old sessions show those calls as ordinary
  tool calls.
- kcap never copies such a list into a kcap plan, and the plan instructions say what a plan is for.
- The reminder tied to plan documents, ledger files and task dispatches stays.

## Non-goals

- Storing or showing the list on the server.
- A card for sessions not started in Claude Desktop: no other agent has a list to read.
- Hiding the list tool calls from the transcript.

## Approaches

1. **Read the list from the transcript in the app (chosen).** Works for any recorded session the
   app can show, needs no server or protocol change.
2. Mirror the list into kcap plans: an interim list would replace a session's real plan.
3. Server-side projection: shows it on the web too, but needs a server change for state that is
   only useful while the work runs.

## Behaviour

- Folded by default to one line: the current task's mark, `Tasks <done>/<total>`, the current
  task's title. Opened, it lists every task.
- Shown while at least one task is unfinished; gone when all are done or the list is empty.
- A call counts once its result arrives without an error.
- Claude Desktop updates by position (`advance`, `done`, `start`), and its `wrap_up` call completes
  the whole list. A `wrap_up` with `blocked: true` leaves it as it is: the work waits on the user and
  later updates still count from the same step.
- In an ended session an in-progress task reads as started and does not pulse.
- An update with no list to apply to (older history not loaded) shows nothing.

## Plan wording

Replaces "these tools replace the harness's task list":

> A kcap plan is for mid- to long-horizon work: a spec or plan whose tasks take hours or span
> sessions. Don't record the short list of what you're doing in the next few minutes.

## Left to the builder

Type names, card styling within the composer tray's existing look.
