# Remote Approvals and Interrupt for Steered Sessions

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan step by step. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The owner of a steered terminal session can answer its tool approvals from the web, the desktop app or the mobile app, and can interrupt its turn. The terminal can still answer, as it does today.

**Architecture:** For a terminal session, kcap's `PermissionRequest` command hook records the prompt and returns. Instead, it holds the prompt open through the daemon's steering socket, as a hosted agent's hook holds it through the daemon's HTTP bridge. Claude keeps its own dialog up while the hook waits, so the terminal and kcap race, and Claude takes the first answer. The daemon raises the prompt on the server through the hosted flow, and the server lets the agent's owner answer it. An interrupt reaches the turn in one of two ways. If a prompt is held, the hook answers deny with `interrupt: true`. Otherwise the mod's next poll carries the interrupt, and the mod calls `$.turn.abort`.

**Spec:** `docs/superpowers/specs/2026-11-05-daemon-recording-and-terminal-steering-design.md`, "Attached agent". Its plan leaves this work out. The hosted bridge this plan reuses is `docs/superpowers/specs/2026-08-28-ai2308-permission-prompts-daemon-bridge-design.md`.

**Branches:** this repository's branch, and a kcap-server branch of the same name. kcap-server commit subjects start with `[AI-6367]`. The work has no GitHub issue, so kcap-cli subjects carry no reference.

## What is verified and what is not

**Verified by reading the code:**

1. The server's `RequestPermission2` takes a request from an attached agent. Nothing refuses it. Two guards stop the answer: `PendingRequestAuthorization.AtTerminal` for a live request, and the `IsAttached` check in `PersistedInterruptResolver.IsReachable` for one restored after a restart.
2. A terminal session's hook posts `/hooks/permission-record` and returns. The server does not track that card, so nothing can answer it.
3. The steering socket puts no time limit on a route. Only reading the request and writing the reply have the 10 s deadline, so a route can hold a request open.
4. The broker matches a finished tool to its prompt by tool name and input, from the `post-tool-use` notice.
5. The hosted relay reports a prompt answered in the terminal as a deny (see the note above).
6. The attached runtime refuses every key. The server's `AgentInputGate` refuses keys for an attached agent before they reach the daemon.
7. `AgentRegistered` and `AgentRegisteredResponse` are JSON records on both sides, so a trailing optional field is safe.
8. The record-only path exits 0 when its post fails.
9. The hosted bridge's `HttpListener` cannot see a hook that goes away. Its own doc comment says so.
10. The server already settles a tracked prompt from the transcript. When the tool call's result arrives, `PermissionRequestTracker.Settle` resolves the prompt as allowed, or as denied when the result carries Claude's rejection text. It records the prompt as answered at the terminal (`EndedPrompt.AtTerminal`). In the probe, both a terminal No and an Esc wrote that rejection text. So a prompt the terminal denied does settle, once its transcript arrives.

**Proven by the probe** (Step 1, Claude Code 2.1.334 on macOS, real terminal sessions):

- Claude's dialog stays up while a `PermissionRequest` command hook waits. The first answer wins.
- A hook allow closes the dialog and the tool runs. A hook deny closes it, and the model sees the deny's message. Under the tool, the terminal prints "Allowed by PermissionRequest hook" or "Denied by PermissionRequest hook".
- A hook deny with `interrupt: true` ends the turn with "Interrupted · What should Claude do instead?".
- The permission payload has no `tool_use_id`, but it does have `prompt_id`. `PostToolUse` carries the tool's id, and the same name and input as the prompt.
- **The terminal allows first:** the tool runs and `PostToolUse` fires. The hook is left waiting, with no signal, even after the turn ends.
- **The terminal denies first,** with No or Esc: the turn ends with "Interrupted", and Claude sends the hook SIGTERM. No `Stop` and no `PostToolUseFailure` fire.
- **A late hook answer**, after the terminal answered, is parsed and then ignored. That held with the session idle, in a later turn and while another prompt's dialog was open. The one exception: a late deny with `interrupt: true` that arrives while the tool the terminal allowed is still running stops that tool and the turn. A late plain deny at the same moment is ignored.
- `$.turn.abort({ turnId })` from a mod timer works in two situations:
  - mid-turn, it stops the turn (`isAborted: true`) with no interruption marker;
  - with a dialog open, it closes the dialog, aborts the turn and sends the hook SIGTERM.

  No `Stop` fires in either case.
- The mod's timers keep firing while a dialog is open.
- A plugin prompt still lands after each kind of interrupt: a hook deny with `interrupt: true`, a terminal Esc on a dialog, and `$.turn.abort`.

**Not run anywhere:** steering end to end on Linux or a macOS VM (AI-6366), and the steering socket on Windows. This work adds nothing platform-specific to the socket, so it has the same gaps.

## Surfaces

| Surface | Change |
|---|---|
| Hook | When kcap's policy does not answer, the prompt is held through the steering socket if the daemon takes it, and recorded as today if not. The hook reports finished tools to the same socket. |
| Daemon | Three new steering routes: `/permission`, `/settled` and `/interrupted`. The bridge raises an attached agent's prompt through the hosted flow, without running policy a second time. The attached runtime turns Escape into an interrupt. |
| Mod (`kcap/steering`) | Declares the interrupt control on attach, keeps the main loop's turn id, and aborts the turn when `/next` says so. |
| Server | Marks a prompt the daemon raised, and lets the owner answer it, both live and after a restart. Records "answered at the terminal". Cancels the prompts of a registration that ended. Lets Escape through to an attached agent that declares interrupt. |
| Web | An answer card for a prompt the daemon raised, for the owner only. Interrupt is enabled for an attached agent that declares the control. |
| Desktop app | The same as the web, decided per request instead of per agent. |
| Mobile app | Reads the same per-request flag. |

## The race

1. The hook runs kcap's policy first, as today. If the policy answers, the hook stops there.
2. Otherwise the hook finds the steering socket of this profile's daemon and posts `/permission`, with the payload the hosted bridge takes.
3. The daemon takes the prompt only when both are true:
   - a live attachment holds the session;
   - the server's reply to that attachment's registration said the server takes remote approvals.

   Otherwise the daemon replies `taken: false` at once. An older daemon replies 404. In both cases the hook records the prompt as today and returns.
4. If the daemon takes the prompt:
   - it registers it with the broker;
   - it publishes it to the desktop app;
   - it raises it on the server through the hosted flow, and the server marks it as raised by the daemon.

   The route then waits for an answer.
5. Meanwhile Claude shows its dialog, and the first answer wins.
   - **A remote answer first:** the server pushes the answer and the broker settles. The route replies with the decision, and the hook prints it. Claude closes the dialog and allows or denies. A deny carries the message "Denied in kcap", which the model sees.
   - **The terminal allows first:** Claude runs the tool and leaves the hook waiting. kcap's `post-tool-use` hook posts `/settled` with the tool's name and input. The broker withdraws the prompt, the daemon tells the server that the terminal allowed it, and the route replies with no decision. The hook exits 0 with no output.
   - **The terminal denies first:** Claude ends the turn and sends the hook SIGTERM, and no other hook fires. The route sees its connection close, withdraws the prompt, and tells the server that the terminal denied it.
6. On this path the hook never exits 2 and never prints a decision that nobody gave. If anything fails, the dialog stays with the terminal.

Why the command hook rather than a mod hook on `classic.PermissionRequest`:

- The command hook path is the one hosted agents already use. It has an 86400 s timeout, kcap's policy in front of it and the broker behind it.
- A mod hook has only 10 s of its own time and an unknown limit on `$` calls.
- Nothing shows that a mod hook learns when the terminal has answered.

## What each person sees

| Where | Prompt the daemon raised | Record-only prompt (older CLI, no daemon or older server) |
|---|---|---|
| Terminal | Claude's dialog, as today. When a remote answer wins, the dialog closes, and the tool runs or is refused, under the line "Allowed by PermissionRequest hook" or "Denied by PermissionRequest hook". | As today |
| Web, desktop app and mobile, as the owner | The approval card with Allow and Deny, and the line "Also waiting at the terminal". When the terminal answers, the card ends with "Answered at the terminal". | "Waiting for approval at the terminal" |

Only the owner can answer, with or without shared agent privileges, because attached agents are owner-only. The copy is in `AttachedAgentCopy` on both sides, and the web and mobile apps use the same words as the desktop app.

## How an interrupt reaches the turn

1. The mod's `/attach` sends `controls: ["interrupt"]`. The daemon forwards this on the attached registration, and the server keeps it on the agent and sends it to the clients. An older mod sends no controls, so Interrupt still says "Interrupt it in its terminal".
2. In the web and the desktop app, Interrupt sends Escape, as it does for a hosted agent. The server's input gate lets Escape through from the owner to an attached agent with the control. Every other key is still refused.
3. The attached runtime turns Escape into an interrupt:
   - **The session has a prompt held by the daemon:** the broker settles it as deny with `interrupt: true`, and the hook's answer ends the turn.
   - **The mod's last poll said it was idle:** the daemon drops the interrupt, because there is no turn to stop.
   - **Otherwise:** the daemon queues the interrupt, and the mod's next `/next` carries it. The mod polls every second. A queued interrupt expires after 10 s, so a late poll cannot stop a later turn.
4. The mod calls `$.turn.abort({ turnId })`, with the id from the main loop's `turn.start`. Then it posts `/interrupted` with the result: aborted, or no turn was running. If the turn was aborted, the daemon withdraws the session's held prompts.

`$.turn.abort` also closes an open dialog, so the held-prompt branch is a shortcut that skips the poll. It is not the only way through.

**`interrupt: true` goes out only for an explicit Interrupt, never on a remote Deny.** A late deny with `interrupt: true` stops a tool that the terminal allowed a moment earlier. For an Interrupt, that is what the person asked for. For a Deny, it would undo the terminal's answer.

## Failure cases

| Case | What happens |
|---|---|
| The mod detaches, or Claude exits, with a prompt held | The broker settles `agent_gone`, the daemon resolves the server card as cancelled, and the route replies with no decision. If Claude is still running, its dialog stays. |
| The daemon restarts with a prompt held | The hook's connection breaks. The hook records the prompt as today and exits 0, so the composer shows "Waiting for approval at the terminal" again. When the old registration ends, or the mod's new attach replaces it, the server cancels that registration's prompts, so nobody can answer the stale card. |
| The server restarts with a prompt held | The tracker comes back empty, but the `InterruptIssued` event survives with its mark. The owner's answer goes through `PersistedInterruptResolver`, which can now reach an attached agent for a marked prompt. The answer is pushed to the daemon, and the daemon's wait on the server settles the broker. A record-only prompt stays with the terminal. |
| A remote answer arrives after the terminal allowed | There is a short window between the terminal's allow and the `/settled` notice. A remote answer can win on the server in that window. The hook prints it, and Claude ignores it (proven by the probe). The card then shows the remote answer, although the terminal decided. The transcript shows what really happened. The window is as long as `post-tool-use` takes to post. |
| A remote answer arrives after the terminal denied | Claude has already sent the hook SIGTERM, so the route's reply has nowhere to go. The route withdraws the prompt as soon as the connection closes. |
| A remote Interrupt arrives after the terminal allowed | The deny with `interrupt: true` stops the tool that is running, and the turn. This is what an Interrupt is for. |
| Claude exits with a prompt held | The hook's connection closes, and the route reports a terminal deny, unless the daemon already knows the attachment ended. In that case it reports `cancel`. |
| An older daemon, server or mod | Older daemon: `/permission` returns 404, so the hook records the prompt only. Older server: the registration reply has no remote-approvals field, so the daemon replies `taken: false` and the hook records only. Older mod: it declares no controls, so Interrupt stays blocked. |
| Anyone but the owning daemon reports a terminal answer | Refused. The hub method takes the call only from the daemon connection that owns the agent. |

## Decisions

The owner agreed to all three.

1. **Hosted agents too.** Hosted and attached agents share the relay that reports a terminal answer as a deny. For both, a prompt withdrawn because the tool finished is reported as allowed at the terminal, and one withdrawn because the agent or the daemon went away is reported as cancelled. This fixes the hosted cards too. A steered prompt whose hook went away is reported as denied at the terminal, because that is how a terminal deny looks. The hosted bridge cannot see its hook go away, so a hosted prompt the terminal denied waits for the transcript to settle it, as it does today.
2. **Mobile** is in the server branch, limited to reading the per-request flag. Anything more becomes a loose end.
3. **The probe** runs real Claude processes on this Mac. They load only the probe's plugins and no user settings, and run with none of this session's environment, so neither the installed kcap nor its daemon sees them.

## Steps

The cycle for each step: write the tests, run them and see them fail, implement, run them and see them pass, then commit. In kcap-cli, run one suite at a time:

```bash
env -u KCAP_SESSION_ID dotnet run --project test/<Project>/<Project>.csproj -- --treenode-filter "/*/*/<Class>/*"
```

The order is:

1. Step 1.
2. S1 to S4, the wire.
3. C1 to C5.
4. S5, S6 and C6, the clients.

The server branch merges first.

### Step 1: Probe (scratch work, nothing merges; this is the gate)

- [x] **Build** in the session scratchpad:
  - a plugin whose `PermissionRequest` command hook waits for its answer on a file and logs what happens to it;
  - loggers for `PreToolUse`, `PostToolUse`, `PostToolUseFailure`, `Notification`, `UserPromptSubmit` and `Stop`;
  - a mod that logs the turn ids from `turn.start`, and on a trigger file either calls `$.turn.abort` or submits a prompt, from `$.clock.every`.
- [x] **Run** Claude in tmux with `--setting-sources project --permission-mode default`, the two probe plugins and an empty environment. Results:

| Case | Result |
|---|---|
| The hook waits | The dialog is shown |
| The hook allows first | The dialog closes, the tool runs, and `PostToolUse` fires |
| The hook denies first, with a message | The model sees the message. No `PostToolUseFailure` fires, only `Stop` at the end of the turn |
| The hook denies first, with `interrupt: true` | The turn ends with "Interrupted". No `Stop` fires. A plugin prompt still lands afterwards |
| The terminal allows first | The tool runs and `PostToolUse` fires with the prompt's name and input. The hook is left waiting, with no signal |
| Then the hook answers late: idle, during a later turn, or during another prompt's dialog | Parsed, then ignored |
| Then the hook answers late with `interrupt: true`, while the allowed tool still runs | The tool is stopped and the turn ends in error |
| Then the hook answers late with a plain deny, while the allowed tool still runs | Ignored. The tool finishes |
| The terminal denies first, with No or Esc | The turn ends with "Interrupted". The hook gets SIGTERM. No `Stop` and no `PostToolUseFailure` fire |
| `$.turn.abort` during a turn | The turn stops (`isAborted: true`) with no marker. No `Stop` fires. A plugin prompt still lands afterwards |
| `$.turn.abort` with a dialog open | The dialog closes, the turn is aborted and the hook gets SIGTERM. A plugin prompt still lands afterwards |
| The mod's timers while a dialog is open | They keep firing |

- [x] **Gate: passed.**
  - The dialog shows while the hook waits.
  - Claude ignores a late answer, except a late `interrupt: true` while the allowed tool runs. That exception is why `interrupt: true` goes out only for an Interrupt.
  - After a terminal allow, `post-tool-use` reports the tool. After a terminal deny, no hook reports it, but the hook's own SIGTERM does. So the route watches its connection, and `stop` is dropped from the plan.
- [x] **Record** the results in this plan, and commit that change alone: `Record the remote approvals probe's results`.

### Server branch

- [x] **S1. The owner answers prompts the daemon raised.**
  - `StartPermissionFlowAsync`, which both waiting flows share, stamps `ClaudeCodePermissionExtension.Answerable` on the event. It means a hook is waiting for this prompt's answer, so kcap can answer it. A record-only event has no stamp.
  - `PendingPermission` and the clients' `PendingInterrupt` carry `Answerable`. An older server sends false, so a client keeps an attached agent's prompt at the terminal.
  - `AgentActivityShaping` counts only prompts that are not answerable towards `AwaitsTerminalApproval`.
  - The decision push goes to the request's own agent, not to whichever entry the session lookup finds first. `RequestPermission2` likewise takes the calling daemon's live agent on the session: a session keeps the entries of agents that ended on it, such as the hosted agent an attachment took over.
  - Questions stay terminal-only for an attached agent. The owner now gets notified of its permission prompts, as for a hosted agent.
  - In `PendingRequestAuthorization`, an attached session's permission prompt is answered by its owner only, whether shared privileges are on or off. The tracker holds only prompts a hook waits on, so a record-only prompt is never live there.
  - `PersistedInterruptResolver.IsReachable` lets a restored prompt reach an attached agent only when it is marked `Answerable`.
  - Tests in `AttachedAgentTests`, `AgentPrivilegeAnswerPathTests` (every answer route), `AgentInstanceActivityTests`, `PendingInterruptMappingTests`, `StartHostedPermissionFlowTests` and `CapacitorHubRequestPermissionTests`:
    - the owner answers a prompt the daemon raised, live and after a restart;
    - a participant who holds both privileges is refused;
    - an attached session's question stays the terminal's;
    - nobody can answer a record-only prompt, live or restored.
  - Commit: `[AI-6367] Let an attached agent's owner answer its daemon-raised prompts`
- [x] **S2. Let the daemon report a terminal answer.**
  - A daemon-only hub method, `PermissionAnsweredAtTerminal(PermissionAnsweredAtTerminalRequest)`, takes the allow or deny the daemon saw and settles the prompt through `PermissionRequestTracker.SettleAtTerminal`, as the transcript would.
  - The call still owes its transcript result. When that result arrives, it pays the debt instead of settling an identical prompt raised later.
  - Only the daemon connection holding the agent may call it, and a report naming neither allow nor deny is refused.
  - Tests in `CapacitorHubPermissionAnsweredAtTerminalTests` and `PermissionRequestTrackerTests`:
    - the owning daemon's report settles the prompt as the terminal's answer;
    - another connection's report is refused;
    - a report after the transcript settled the prompt changes nothing;
    - an answer the reporter may not give leaves the prompt pending.
  - Commit: `[AI-6367] Let the daemon report a prompt its terminal answered`
- [x] **S3. Cancel the prompts of a registration that ended.**
  - A daemon-raised prompt records the daemon instance that raised it, as `AttachedPromptOrigin` on `PermissionRequestEntry.RaisedThrough`. Only that process holds the prompt's hook.
  - `AttachedPromptExpiry` sweeps on `AgentSignal.InstancesChanged`. It cancels a prompt once its daemon no longer holds a live attachment of the agent, and records the prompt as ended with its agent.
  - A reconnect of the same process keeps the prompt, because the registry moves an agent to another process only by re-stamping its instance. A restarted daemon loses it.
  - Tests in `AttachedAgentPromptTests` and `PermissionRequestTrackerTests`:
    - the agent unregistering;
    - a replacing attach;
    - the attachment lapsing while its daemon is away;
    - the daemon reconnecting, and restarting;
    - another agent's prompts staying pending.
  - Commit: `[AI-6367] Cancel the prompts of an attached agent that went away`
- [x] **S4. Advertise remote approvals and interrupt.**
  - `AgentRegisteredResponse.RemoteApprovals`, a trailing `bool?`: true for every registered attachment.
  - `AgentRegisteredArgs.Controls`, a trailing `string[]?`, sent on every announcement. Its tokens are in `AttachedAgentControls`, so far only `interrupt`.
  - The server keeps the control on the entry as `ModInterrupts`, and shows it to the clients as `mod_interrupts` on the public `AgentInstance`.
  - The new `AgentInputKind.Escape`, mapped by `AgentInputGate.KindOfKey`, is decided like `Keys` for a hosted agent. `AgentInputGate` lets Escape through from the owner to an attached agent with `ModInterrupts`, through the hub and the web route.
  - Tests:
    - in `AttachedAgentTests`, `AgentInputGateTests`, `CapacitorHubInputGateTests` and `AgentControlWebDataServiceTests`:
      - Escape from the owner passes;
      - Escape from anyone else is refused;
      - other keys stay refused;
      - an agent without the control refuses Escape;
    - the registration answer and the stored control;
    - the store mapping;
    - the wire shape.
  - Commit: `[AI-6367] Let an attached agent's owner interrupt it when its mod can`
- [x] **S5. Web.**
  - `AgentPrompt` marks every permission a tracker holds `Answerable`, since only a waiting hook or ACP agent raises one there. Built as not answerable, a daemon-held prompt would have read as waiting at the terminal.
  - `AnswerablePrompts.OfAttached()` keeps the answerable permissions and drops the question. The web's live view offers those for an attached agent, and `AgentLiveService` takes an answer to them; the store still lets only the owner answer, as S1 made it.
  - `AwaitsTerminalApproval` holds only for a permission the session only recorded, read from the tracked prompts and the events, as `AgentActivityShaping` reads it.
  - `AgentInstanceView.ModInterrupts` reaches `AgentChatContext`. `InterruptBlocked` applies to an attached agent without it, and Interrupt sends Escape.
  - In `AgentInputSlot`, the permission card takes the slot ahead of the terminal-approval notice, and says "Also waiting at the terminal" for an attached agent.
  - Tests in `AgentPromptTests`, `AgentLiveStateViewMappingTests`, `AgentLiveServiceTests`, `AgentInstanceViewMappingTests`, `AgentInputSlotTests` and `HostedAgentLiveBindingTests`. 15 inversions each failed their tests.
  - Commit: `[AI-6367] Answer and interrupt a steered session from the web`
- [x] **S6. Mobile** (if the owner agrees).
  - `MobilePermissionState.WaitsAtTerminal` holds for an attached session's interrupt unless it is a permission marked `Answerable`. `CanAnswer` and `WaitingOn` follow it, so the owner answers a held permission from the app; a question stays at the terminal whatever it is marked.
  - The agent screen writes its "waiting at the terminal" line only for what `WaitsAtTerminal`. A held permission is the request card the Decisions feed already gives it.
  - `NowRows` needed no change: the server's `AwaitsTerminalApproval` already counts only recorded prompts (S1), and a held prompt's decision makes the row "Waiting on you".
  - Tests in `MobilePermissionStatePrivilegeTests` and `AgentViewModelTests`. 5 inversions each failed their tests.
  - Commit: `[AI-6367] Answer a steered session's prompts from the mobile app`

### CLI branch

- [x] **C1. The daemon holds a steered prompt.**
  - `/permission` on the steering socket finds the live attachment by session id. It replies `taken: false` when there is none, or when the attachment's latest registration carried no `RemoteApprovals`. A lost connection clears the flag until a registration sets it again. At most 8 prompts wait at once, half the socket's connections, so the mods' polls always find one; a ninth is handed back.
  - Otherwise `LocalPermissionBridge.HoldSteeredAsync` registers the prompt under the attached agent's id, publishes it to the desktop app and starts the server leg. It replies with the decision, or with `taken: true` and no output.
  - The endpoint watches each connection while its route runs. A close withdraws the prompt as `hook_gone`, or as `agent_gone` once the attachment has ended.
  - A steered prompt is never denied for want of an answer. A server leg that cannot begin, with no app showing the prompt, hands it back.
  - `ModAttachments.Ended` tells the broker whenever an attachment's process stops being the attached one. `WithdrawAttachment` then settles its prompts as `agent_gone` without barring the agent id, which the session attaches under again.
  - The broker's withdrawal sources now say what they prove:
    - `tool_settled` is used only for a finished call's own notice, and is reported as allowed at the terminal;
    - `hook_gone` is reported as denied at the terminal;
    - `turn_ended` (the turn's end) and `transcript` (the app's withdraw) are not reported, and the server settles them from the transcript;
    - `agent_gone` and `daemon_shutdown` are reported as `cancel`;
    - a server without `PermissionAnsweredAtTerminal` is told nothing.
  - Tests in `SteeringPermissionRouteTests` (over a real socket), `LocalPermissionBridgeInteractiveTests`, `PermissionPromptBrokerTests`, `ModAttachmentsTests`, `SteeringEndpointTests` and the Core wire tests. Each was seen failing against an inversion of the code it pins.
  - Commit: `Hold a steered session's prompt for a remote answer`
- [x] **C2. `/settled`.**
  - It takes the body the hook sends a hosting daemon's `tool-settled`, read by the same `LocalPermissionBridge.ReadToolSettled`. The broker's `WithdrawSettled`, shared with the orchestrator, retires the call it names under the attached agent's id, or with no call the turn it ended.
  - Tests in `SteeringPermissionRouteTests`: a finished call is reported allowed at the terminal and the hook is told nothing, and a turn's end withdraws the prompt and tells the server nothing. `SteeringEndpointTests` covers the bodies it refuses.
  - Commit: `Withdraw a steered prompt its terminal answered`
- [x] **C3. The hook.**
  - `SteeringSocketClient` posts to the steering socket of this profile's daemon, the one `kcap daemon steering-socket` names to the mod. It sends nothing while there is no socket file, and never goes through a proxy.
  - `PermissionRequestCommand` holds the prompt there after kcap's policy, for a session that is neither hosted nor excluded, with the payload the hosted bridge takes. It prints the daemon's decision, or nothing when the terminal answered. A 404, a non-200, `taken: false`, a reply it can't read, or a transport failure before or during the wait records the prompt as before. The hook exits 0 in every case.
  - `ClaudeHookCommand` posts a finished call's `/settled` for a session with no hosting daemon, with the body the hosted `tool-settled` takes. `DaemonBridgeRelay.ToolSettledBody` builds both. Each post is capped at 1 s and never runs past the hook's budget.
  - Measured with the AOT binary on a loaded Mac, 60 runs each: the `PostToolUse` hook took a median of 27.6 ms with the socket listening and 27.1 ms with none. The hook also runs async in Claude, so the notice goes on every call, and no held-prompt marker was added.
  - Tests in `PermissionRequestSteeringTests` and `ClaudeHookSteeringSettledTests`, against `FakeSteeringSocket` on the temp daemons directory's steering socket. One checks that the hook keeps its side of the connection open while it waits, which the daemon would otherwise read as the terminal's deny. Each was seen failing against an inversion of the code it pins.
  - Commit: `Send a terminal session's prompts to its steering daemon`
  - A question (`AskUserQuestion`) is never sent there, since a terminal answer would reach the server as a deny and the question would be recorded as denied. `PermissionRequestSteeringTests` covers it, and fails against an inversion.
  - Commit: `Leave a steered session's questions to its terminal`
- [x] **C4. The daemon interrupts.**
  - `/attach` takes `controls`: at most 16 tokens, each up to 32 letters, digits, `_`, `-` or `.`. With `interrupt` among them, the registration carries `Controls: ["interrupt"]` on every announcement, a restarted daemon's included. The attachment file keeps the flag; a file written before it reads as no controls until the mod attaches again.
  - The server's Escape for an attached agent goes to `ModAttachments.TakeKey`, ahead of the hosted agents. Every other key is dropped.
    - **A prompt is held for the agent:** the broker's `Interrupt` settles all of them, its subagents' too, as a deny with source `interrupted`, owing nothing. The hook prints a deny with the message "Interrupted in kcap" and `interrupt: true`. The server's card is cancelled, as when the agent goes away.
    - **The mod's last poll was idle:** the interrupt is dropped.
    - **Otherwise:** the runtime queues it. A busy poll carries `{"interrupt":true}`, unless a prompt held since then takes it. An idle poll drops it, and it expires after 10 s.
  - `/interrupted` takes `aborted` or `no_turn`. An aborted turn, reported by the attached process, interrupts the prompts still held for the agent.
  - Tests in `ModAttachmentsTests`, `SteeringPermissionRouteTests` (over a real socket), `SteeringEndpointTests`, `PermissionPromptBrokerTests` and the Core wire tests. Each was seen failing against an inversion of the code it pins.
  - Commit: `Interrupt a steered session's turn from kcap`
- [x] **C5. The mod.**
  - The typings get `$.turn.abort` and its `turn.abort` event.
  - `register.ts`:
    - sends `controls: ["interrupt"]` on every attach;
    - keeps the main loop's turn id in the store with the running turn, so a reload mid-turn can still abort it; a subagent's turn never replaces it;
    - on a poll carrying `interrupt`, calls `$.turn.abort` with that id and posts `/interrupted` with `aborted`. It posts `no_turn` when the engine refuses the id because the turn has ended, or when no id was kept, as in a store an older load wrote.
  - Tests in `register.test.ts`, whose test world now plays the engine's running turn and the daemon's queued interrupts. Each was seen failing against an inversion of the code it pins. `claude plugin validate --strict kcap/steering` and `claude plugin test kcap/steering` pass on Claude Code 2.1.335.
  - Commit: `Abort the turn when kcap interrupts a steered session`
- [x] **C6. The desktop app.**
  - `AgentViewerAccess.WaitsAtTerminal` holds for a steered session's question, and for a permission no hook waits on kcap to answer. `PendingPermissionRequest.Answerable` is true for every prompt this machine's daemon holds and every live push. A reconciled Claude permission takes the server's `answerable` mark, and an ACP one is always answerable. `OffersAnswers`, `CanAnswer`, `WaitingOn` and the desktop notification's actions follow it.
  - A remote workspace admits the local lane's card for the same agent in the same session, when this machine's daemon is on the app's server. The app opens a steered session as its server row, and the daemon's copy of a held prompt hides the server's, so without this the prompt showed no card at all.
  - While a card offers answers for a steered session, it says "Also waiting at the terminal". A held prompt that leaves under `tool_settled` or `hook_gone` (`PermissionSettlementSources`, shared with the broker) leaves "Answered at the terminal" in the composer hint, until the owner types or another prompt arrives. The server lane carries no settlement source, so only a prompt this machine's daemon held can say it.
  - `mod_interrupts` reaches `AgentRow.ModInterrupts` for an attached agent only. `ServerChatInput.CanInterrupt` and the chat tab's interrupt follow it, and send Escape through the server lane.
  - Tests in `RemoteSessionViewModelTests` (through the chat tab it hosts), `PendingCardViewModelTests`, `PendingCardsViewModelTests`, `PermissionServiceTests`, `InterruptReconciliationTests`, `DesktopNotificationCoordinatorTests`, `AgentRowTests` and `WireShapeTests`. 15 inversions each failed their tests.
  - The web and mobile cards do not end with "Answered at the terminal": S5 and S6 left it out.
  - Commit: `Answer and interrupt a steered session from the desktop app`
- [x] **Before each PR:**
  - CLI branch: the AOT publish has no IL3050/IL2026 warnings; `scripts/check-duplication.sh` finds no family beyond the baseline; `scripts/check-comment-rules.sh` passes. The Steering section of `help-daemon.txt` says what the apps can answer and interrupt: `Describe remote approvals and interrupt in the steering help`.
  - Server branch: its tests run again before it is pushed.

## Out of scope

- Answering a steered session's questions (`AskUserQuestion`) remotely. They keep the record-only path. This is a loose end.
- Steering on Linux, a macOS VM and Windows (AI-6366).
