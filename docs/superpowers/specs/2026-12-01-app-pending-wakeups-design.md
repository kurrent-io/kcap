# Pending wake-ups in the desktop app

## Why

A hosted agent that calls kcap's `schedule_wakeup` (kcap-flows MCP) ends its turn, and the app then shows it as
**Idle**. The only trace of the wake-up is the agent's own sentence in the chat ("I scheduled a wake-up for 12:59
UTC to check again"). That sentence scrolls away as soon as the user asks something else, and in the sidebar a
session waiting for a wake-up looks exactly like one with nothing to do. The user opens idle sessions to find out
why they are idle, only to learn they are waiting.

The user wants to know, without reading the chat, that a wake-up is coming, when it fires, and how long is left.

## Goals

1. **Composer strip.** In the open session, while it has at least one pending wake-up, show a strip above the
   composer, in the same place and style as the Background tasks banner (`ChatTabView.axaml`,
   `BackgroundTasksBanner`).
   - Header: a bell, "Wake-up in 4:32", counting down every second. With several pending, the header shows the
     soonest and a count.
   - Folded by default, like Background tasks. Expanded, one row per pending wake-up: local fire time ("13:59",
     with the date when it is not today) and the first line of the prompt. The full prompt is reachable from the
     row: wrapped text or a tooltip, the builder's choice.
   - Once a row's fire time has passed and the server still lists it as pending or claimed, the row reads
     "Waking up…" without a countdown. If the server still lists it as pending after the settle re-read (see
     Triggers), the agent could not be reached: the daemon is offline or a restart has not finished. The row then
     reads "Overdue since 13:59" and stays for as long as the server holds the wake-up, because it can still be
     delivered late.
   - The strip disappears when no pending wake-up is left: the prompt was delivered, or the wake-up was cancelled
     or dropped.
2. **Sidebar bell.** A session row in the rail shows a bell while that session has a pending wake-up. Its status
   tooltip gains one fact: "Wake-up at 13:59 (in 4m)". Minute precision is enough there.
3. **The status word does not change.** A waiting agent still reads "Idle". The bell adds the wake-up, it does not
   replace the status.

## Non-goals

- Claude Code's own `ScheduleWakeup` / `/loop` wake-ups. They exist only in the transcript, so the sidebar could
  not show them for sessions that are not open.
- Cancelling from the app. The web app's agent page already has a cancel button.
- The tray, `kcap agent list`, or any other surface.
- Settled wake-ups (sent, confirmed, unconfirmed, cancelled, dropped). They are not shown, not even briefly.
- Any server, daemon or CLI change.

## Anti-goals

- **A stale bell or strip.** A wake-up shown as pending after it fired or was cancelled teaches the user to
  ignore the indicator. Every way a wake-up can settle must clear it within seconds when the app can observe it
  (see Triggers).
- **Background polling of every session.** Reads happen only when something can have changed. The one cadence
  is a once-a-minute re-read of a session while one of its wake-ups is overdue, and it stops when that wake-up
  settles.
- **Status colours.** A pending wake-up is not an outcome, an attention state or running execution. The bell and
  the countdown use the text and muted brushes, never `KcapSuccess*`, `KcapWarning*` or `KcapPurple*` (see the
  root `AGENTS.md`).

## Approaches

- **A: re-read when something can have changed (chosen).** The app keeps one per-session store of pending
  wake-ups, which both the strip and the bell read from. It reads the existing `GET /api/wakeups?session_id=` for
  a hosted agent at the moments listed under Triggers. It is app-only, on an endpoint that already exists. The gap:
  a wake-up cancelled from the web page stays shown until its fire time passes, when the re-read clears it.
- **B: a new server endpoint for all the user's pending wake-ups**, polled every 30 to 60 seconds. It closes the
  web-cancel gap within a minute, but needs a kcap-server change and the cross-repo schema update first, and it
  polls even when nothing is pending.
- **C: the daemon carries the next wake-up in its agent status.** It would be live everywhere (tray, CLI), but it
  touches the server, the daemon and the local IPC, and agents on another machine would still need B.

The user chose A. B or C can follow if the tray or the CLI should show wake-ups.

## The server contract (already deployed)

`GET {server}/api/wakeups?session_id={id}`:

```json
{ "wakeups": [ { "wakeup_id": "…", "state": "pending", "fire_at": "…", "scheduled_at": "…",
                 "prompt": "…", "outcome": null, "settled_at": null } ] }
```

- Ordered by fire time. It includes wake-ups settled in the last 24 hours; the app keeps only `pending` and
  `claimed`.
- It includes wake-ups moved into this session from an earlier one. The server moves a wake-up to a restart's
  successor session only when it fires (`WakeUpScheduler.FireAsync`), so until then only the old session id
  lists it (see Known gaps).
- **Owner only.** A session the caller does not own is refused with an error code
  (`WakeUpRefusals.ToError` in kcap-server maps the refusals). The server gives the same refusal for a session it
  has not processed yet, which is likely just after a launch. Treat a refusal as "no wake-ups for now" and read
  again on the next trigger.
- **Late delivery.** A wake-up whose agent cannot be reached at its fire time stays `pending` until the server's
  late-delivery grace runs out (60 minutes by default, `WakeUpOptions`). A claim can last up to 2 minutes and fall
  back to `pending`. The scheduler sweeps every 15 seconds.
- **Feature off.** With `Features:AgentWakeUps` off, nothing is mapped under the route: a 404 or 405 with no
  `error` field. Treat it as "this server has no wake-ups" and stop reading until the server or sign-in changes.
- The prompt is at most 4 KB of UTF-8, written by the agent for itself.

The server source is in the sibling clone `kcap-server` (`src/Capacitor.Api.Public/WakeUps/`,
`src/Capacitor.Server.Services/WakeUps/WakeUpService.cs`).

## Which sessions are read

Only rows that can have a wake-up the viewer may list: a daemon-hosted agent with a `SessionId` that is not
attached (`!IsAttached`) and not ended or failed, and is either

- a local row (`AgentOrigin.Local`), gated on the local daemon recording to the app's server the way
  `PullRequestToneCache.Polled` gates it (`LocalDaemonOnAppServer`), or
- a remote row (`AgentOrigin.Remote`) known to be the viewer's own (`OwnerIsViewer == true`). A remote row from
  the registry alone carries no owner, and it may be a teammate's agent, which the endpoint always refuses. Such a
  row gets its bell once the server listing has merged into it.

Server rows (`AgentOrigin.Server`), pending launches, terminal sessions and subagent panes are never read.

## Triggers

The store re-reads one session when:

1. **It first becomes readable.** The app starts, or a new row appears that matches the filter above.
2. **Its turn ends.** `AwaitingInput` turns true, or its status turns `Idle`. An agent schedules and then ends its
   turn, so this catches every wake-up the agent schedules, in open and unopened sessions alike.
3. **The open session's transcript settles a wake-up call.** A successful result for kcap's `schedule_wakeup` or
   `cancel_wakeup`, bare or in the `mcp__…__` form. This needs its own matcher: `ScheduledPrompts.IsWakeUpTool`
   is private, does not match `cancel_wakeup`, and also matches Claude Code's own `ScheduleWakeup`, which is out
   of scope. It has the same shape as `PlanActivity` raising `PlanWritten`, and it makes the open session's strip
   appear without waiting for the turn to end.
4. **A pending row's fire time arrives**, and once more after a short settle delay (around 30 seconds, the builder's
   call) if the server still lists it as pending or claimed, because the server claims and then sends.
5. **A wake-up is overdue.** While the server still lists one past its fire time and settle delay, its session is
   re-read once a minute until that wake-up settles.
6. **Sign-in completes** (`ServerClients.NotifySignInCompleted`): every cached entry is dropped and every
   readable session is read again.

A row that leaves the rail or ends drops its entry, and its timers with it.

Reads are single-flight per session: a trigger during a read queues at most one follow-up. A failed read
(unreachable, 5xx) keeps the last good entry, and the next timed trigger retries it. A wake-up stays shown for as
long as the latest successful read lists it as pending or claimed. The exception: when no read has succeeded since
its fire time, it is dropped once that fire time is an hour old, matching the server's default late-delivery grace,
so an unreachable server cannot leave a bell up for good.

## Where it goes

The builder settles the exact split. The existing patterns to follow:

- **Client:** a `SessionWakeUpsClient` beside `src/Capacitor.Cli.Core/Plans/SessionPlansClient.cs`, AOT-safe
  (source-generated JSON).
- **Source:** a `ServerWakeUpSource` like `src/Capacitor.App/Services/ServerPlanSource.cs`, on
  `AuthenticatedServerReads<T>`, registered in `ServerClients` for teardown and `InvalidateAuthentication`, and
  created where `App.axaml.cs` creates the plan source.
- **Store:** one app-wide `PendingWakeUps` store keyed by session id, exposing
  `IObservable<IReadOnlyDictionary<string, …>>` the way `RailSessionViewModel` already takes `pullRequests` and
  `agentsRunningWork`. The store owns the triggers and fire-time timers, all on a `TimeProvider`.
- **Strip:** a `WakeUpsBannerViewModel` on `ChatTabViewModel`, beside `Tasks`
  (`BackgroundTasksViewModel`), with a 1-second tick that runs only while the strip is visible, the way
  `PulseClock.IsActive` is gated. The view sits in `ComposerColumn` next to `BackgroundTasksBanner` and reuses its
  styling (`kcapGhost tasksToggle`, the raised surface and border).
- **Rail:** the bell on the session row, and the tooltip fact added through
  `SessionStatusDots.Present`'s fact list, so the rail row, the group rollup (`SessionStatusDots.Rollup` from
  `RailGroupViewModel`) and the chat's status card (`ChatTabViewModel.RefreshAgentStatus`) read the same facts.
  "In 4m" refreshes on the rail's `ageTicks`. Today `RefreshAge` only updates `Meta` and skips remote rows, so
  the status has to rebuild on those ticks too, at least for rows with a pending wake-up.
- **Icon:** Lucide `Bell` through `AppIcon`, 12 px in the rail and the strip header, muted brush.
- **Accessibility:** the strip toggle's accessible name carries the count and the soonest time
  ("Wake-ups, 1 pending, next at 13:59, collapsed"). The rail bell has an accessible name too. A per-second
  countdown must not announce itself every second.

## Testing

ViewModel unit tests on `TimeProvider` for the store and the strip: each trigger causes exactly one read, the
pending/claimed filter, the "Waking up…" switch at fire time, the settle re-read, expiry after an unconfirmed fire
time, the refusal and feature-off handling, single-flight, and dropping a removed row. A `*SmokeTests` case only
for real interaction: the toggle folding and unfolding by keyboard. No assertions on brushes, classes or layout.

## Known gaps (accepted)

- **A cancel from the web page** stays shown until the wake-up's fire time passes and the re-read clears it.
- **A restart whose successor gets a new session id.** Until the wake-up fires, only the old session id lists it.
  If the old row has left the rail, the bell is gone after the restart. When it fires, the agent wakes and the
  successor session's next turn end reads it again. The app does not know a successor's predecessor session id
  (`AgentRow` carries none, and the daemon's `ContinuesAgentId` is an agent id), so tracking it is out of scope.
  Claude resumes with `--resume <id>` and keeps its session id.

## Left to the builder

- The header copy for several wake-ups (for example "2 wake-ups · next in 4:32").
- The settle delay and expiry grace values.
- Wrapped text or tooltip for the full prompt.
- File and type names, within the patterns above.
