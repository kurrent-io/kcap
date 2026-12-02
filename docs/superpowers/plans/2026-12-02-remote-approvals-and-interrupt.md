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
4. Claude's permission payload carries no tool id. The broker matches a finished tool to its prompt by tool name and input, from the `post-tool-use` notice. The `stop` notice settles a prompt that the terminal denied, because a deny runs no tool.
5. The hosted relay reports a prompt answered in the terminal as a deny (see the note above).
6. The attached runtime refuses every key. The server's `AgentInputGate` refuses keys for an attached agent before they reach the daemon.
7. `AgentRegistered` and `AgentRegisteredResponse` are JSON records on both sides, so a trailing optional field is safe.
8. The record-only path exits 0 when its post fails.

**Proven only for hosted agents:** that Claude's dialog stays up while the hook waits, and that Claude ignores a hook answer that arrives after the terminal has answered. The AI-2308 design rests on both. I have not watched either myself.

**Unproven, settled by the probe in Step 1:**

- both behaviours above, in a plain terminal session;
- what happens to the hook process when the terminal answers first: killed, stdin closed, or left waiting;
- which kcap hooks fire after a terminal allow and after a terminal deny, and whether `post-tool-use` carries the same name and input as the prompt;
- whether a hook deny with `interrupt: true` ends the turn (the engine's types have the field, but nobody has run it);
- whether `$.turn.abort({ turnId })` from a mod timer ends the turn without dropping later plugin prompts (it did in one spike run);
- whether it closes an open permission dialog, and whether the mod's timers fire while a dialog is open.

**Not run anywhere:** steering end to end on Linux or a macOS VM (AI-6366), and the steering socket on Windows. This work adds nothing platform-specific to the socket, so it has the same gaps.

## Surfaces

| Surface | Change |
|---|---|
| Hook | When kcap's policy does not answer, the prompt is held through the steering socket if the daemon takes it, and recorded as today if not. The hook reports finished tools and turns to the same socket. |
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
   - **The terminal first:** Claude goes on and ignores the hook. kcap's `post-tool-use` hook (the terminal allowed) or `stop` hook (it denied) posts `/settled`. The broker withdraws the prompt, the daemon tells the server it was answered at the terminal, and the route replies with no decision. The hook exits 0 with no output.
6. On this path the hook never exits 2 and never prints a decision that nobody gave. If anything fails, the dialog stays with the terminal.

Why the command hook rather than a mod hook on `classic.PermissionRequest`:

- The command hook path is the one hosted agents already use. It has an 86400 s timeout, kcap's policy in front of it and the broker behind it.
- A mod hook has only 10 s of its own time and an unknown limit on `$` calls.
- Nothing shows that a mod hook learns when the terminal has answered.

## What each person sees

| Where | Prompt the daemon raised | Record-only prompt (older CLI, no daemon or older server) |
|---|---|---|
| Terminal | Claude's dialog, as today. When a remote answer wins, the dialog closes and the tool runs or is refused. | As today |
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

## Failure cases

| Case | What happens |
|---|---|
| The mod detaches, or Claude exits, with a prompt held | The broker settles `agent_gone`, the daemon resolves the server card as cancelled, and the route replies with no decision. If Claude is still running, its dialog stays. |
| The daemon restarts with a prompt held | The hook's connection breaks. The hook records the prompt as today and exits 0, so the composer shows "Waiting for approval at the terminal" again. When the old registration ends, or the mod's new attach replaces it, the server cancels that registration's prompts, so nobody can answer the stale card. |
| The server restarts with a prompt held | The tracker comes back empty, but the `InterruptIssued` event survives with its mark. The owner's answer goes through `PersistedInterruptResolver`, which can now reach an attached agent for a marked prompt. The answer is pushed to the daemon, and the daemon's wait on the server settles the broker. A record-only prompt stays with the terminal. |
| A remote answer arrives after the terminal answered | There is a short window between the terminal's answer and the `/settled` notice. A remote answer can win on the server in that window. The hook prints it, and Claude ignores it because the dialog has closed. The card then shows the remote answer, although the terminal decided. The transcript shows what really happened. The window is as long as one hook takes to post. The probe checks that Claude ignores the late answer. If it does not, this plan stops. |
| The terminal answered and Claude killed the hook | The route sees its connection close and withdraws the prompt. The `/settled` notice that follows finds nothing to settle. |
| An older daemon, server or mod | Older daemon: `/permission` returns 404, so the hook records the prompt only. Older server: the registration reply has no remote-approvals field, so the daemon replies `taken: false` and the hook records only. Older mod: it declares no controls, so Interrupt stays blocked. |
| A web user resolves a prompt as "terminal" | Refused. Only the daemon connection that owns the agent may record a prompt as answered at the terminal. |

## Decisions for the owner

1. **Hosted agents too.** Hosted and attached agents share the relay that reports a terminal answer as a deny. My recommendation is to report "answered at the terminal" for hosted agents as well, which fixes their cards. The alternative leaves hosted agents unchanged and adds a branch for attached ones.
2. **Mobile.** My recommendation is to include it in the server branch, limited to reading the per-request flag. Anything more becomes a loose end.
3. **The probe** starts real Claude processes on this Mac. Each one gets a scratch config directory, a stub daemon on its own socket and no kcap plugin, so neither the installed kcap nor its daemon is touched. It may need a sign-in in that config directory.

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

- [ ] **Build** in the session scratchpad:
  - a plugin whose `PermissionRequest` command hook waits for its answer on a file and logs what happens to it;
  - loggers for `PostToolUse`, `PostToolUseFailure` and `Stop`;
  - a mod that logs the turn ids from `turn.start` and calls `$.turn.abort` from `$.clock.every` when a trigger file appears.
- [ ] **Run** Claude in tmux with them, and record:

| Case | What to record |
|---|---|
| The hook waits | Whether the dialog is shown |
| The hook allows first | Whether the dialog closes and the tool runs |
| The hook denies first: with a message, then with `interrupt: true` | Whether the model sees the message; whether the turn ends |
| The terminal allows first, then the hook answers | What happens to the hook process; whether the late answer is ignored; which hooks fire, with what name and input |
| The terminal denies first | Which hooks fire |
| `$.turn.abort` during a turn | Whether the turn ends and the next plugin prompt still lands |
| `$.turn.abort` with a dialog open | Whether the dialog closes; whether timers fire while it is open |

- [ ] **Gate.** The probe passes when all three are true:
  - the dialog shows while the hook waits;
  - Claude ignores a hook answer that comes after the terminal answered;
  - after a terminal deny, some hook fires that kcap can report.

  If any of them fails, stop and bring the results back to the owner. If only the abort cases fail with a dialog open, the plan stands, because an interrupt during a held prompt goes through the hook.
- [ ] **Record** the results in this plan, and commit that change alone: `Record the remote approvals probe's results`.

### Server branch

- [ ] **S1. The owner answers prompts the daemon raised.**
  - `StartHostedPermissionFlowAsync` stamps `ClaudeCodePermissionExtension.RaisedByDaemon` (nullable) on the event and on the tracked entry.
  - The pending request the clients read gets `TerminalOnly`. It is true for a record-only prompt of an attached session, false for one the daemon raised, and absent from an older server.
  - In `PendingRequestAuthorization`, `AtTerminal` applies only to prompts the daemon did not raise. A prompt the daemon raised for an attached agent is answered by its owner only, whether shared privileges are on or off.
  - `PersistedInterruptResolver.IsReachable` drops its `IsAttached` check for a marked prompt.
  - Check that the decision push finds an attached agent's connection.
  - Tests in `AttachedAgentTests`, `AgentPrivilegeAnswerPathTests`, `CapacitorHubRespondAfterRestartTests` and `AgentStoreDataServiceRespondAfterRestartTests`:
    - the owner answers a prompt the daemon raised, live and after a restart;
    - a participant who holds approve-tool-use is refused;
    - nobody can answer a record-only prompt, live or restored.
  - Commit: `[AI-6367] Let an attached agent's owner answer its daemon-raised prompts`
- [ ] **S2. Record a prompt the terminal answered.**
  - Add `InterruptOutcomes.Terminal = "terminal"`. The server accepts it only from the daemon connection that owns the agent.
  - The card ends with "Answered at the terminal".
  - Tests: the daemon's `terminal` resolves the card, and a web user's is refused.
  - Commit: `[AI-6367] Record a prompt its terminal answered`
- [ ] **S3. Cancel the prompts of a registration that ended.**
  - When an attached registration ends, or a new attach replaces it, the server resolves its open daemon-raised prompts as `cancel`.
  - Tests: one for the daemon disconnecting, one for a replacing attach.
  - Commit: `[AI-6367] Cancel the prompts of an attached agent that went away`
- [ ] **S4. Advertise remote approvals and interrupt.**
  - `AgentRegisteredResponse.RemoteApprovals`, a trailing `bool?`.
  - `AgentRegistered.Controls`, a trailing `string[]?`. The server keeps it on the entry and shows it to the clients as `CanInterrupt`.
  - `AgentInputGate` lets Escape through from the owner to an attached agent with the interrupt control.
  - Tests: Escape from the owner passes, Escape from anyone else is refused, other keys stay refused, and an agent without the control refuses Escape.
  - Commit: `[AI-6367] Let an attached agent's owner interrupt it when its mod can`
- [ ] **S5. Web.**
  - In `AgentInputSlot.razor`, the terminal-approval arm shows only for a `TerminalOnly` prompt. A prompt the daemon raised gets the hosted card, with "Also waiting at the terminal".
  - `InterruptBlocked` applies only when the agent has no `CanInterrupt`.
  - Tests in the UI test project.
  - Commit: `[AI-6367] Answer and interrupt a steered session from the web`
- [ ] **S6. Mobile** (if the owner agrees).
  - `MobilePermissionState`, `NowRows.AwaitsTerminalApproval` and `AgentViewModel` read `TerminalOnly`.
  - Commit: `[AI-6367] Answer a steered session's prompts from the mobile app`

### CLI branch

- [ ] **C1. The daemon holds a steered prompt.**
  - `/permission` route: find the live attachment by session id. If there is none, or the server sent no `RemoteApprovals`, reply `taken: false`.
  - Otherwise, an attached entry into `LocalPermissionBridge`:
    - register the prompt, publish it to the desktop app and start the server leg;
    - reply with the decision, or with none;
    - watch the connection, and withdraw the prompt when the hook goes away.
  - What the daemon reports to the server for an attached agent's prompt:
    - withdrawn because the tool finished (`tool_settled`): `terminal`;
    - the agent went away, the daemon shut down, or the hook went away: `cancel`.
  - Tests in `Capacitor.Cli.Daemon.Tests.Unit`, for the steering routes and the bridge.
  - Commit: `Hold a steered session's prompt for a remote answer`
- [ ] **C2. `/settled`.**
  - It takes the same `ToolSettledNotice` as the hosted relay, and calls the broker's withdraw for the attachment's agent.
  - Commit: `Withdraw a steered prompt its terminal answered`
- [ ] **C3. The hook.**
  - In `PermissionRequestCommand`, add the steered branch after kcap's policy. It never exits 2.
  - It records the prompt as today when:
    - the daemon replies 404 or `taken: false`;
    - the transport fails before the wait;
    - the transport fails during the wait.
  - In `ClaudeHookCommand`, `post-tool-use`, `post-tool-use-failure`, `stop` and `subagent-stop` post `/settled` when the session has no hosting daemon and the steering socket is listening. Each post is capped at 1 s, like the hosted notices.
  - Measure the cost of one connect per tool call. If it is noticeable, send the notice only while a held prompt marks the session.
  - Tests in `Capacitor.Cli.Tests.Unit`, against a fake steering server on a `[TempDir("short")]` socket.
  - Commit: `Send a terminal session's prompts to its steering daemon`
- [ ] **C4. The daemon interrupts.**
  - The controls from `/attach` go on the registration.
  - `ModAttachedAgentRuntime` turns Escape into an interrupt, as described in "How an interrupt reaches the turn": deny with interrupt for a held prompt, otherwise queue it unless the mod is idle, and expire it after 10 s. `/next` carries `interrupt`.
  - `/interrupted` withdraws the session's held prompts when the turn was aborted.
  - Commit: `Interrupt a steered session's turn from kcap`
- [ ] **C5. The mod.**
  - The typings get `turn.abort` and the `turnId` of `turn.start`.
  - `register.ts`:
    - sends the controls on attach;
    - keeps the main loop's turn id;
    - aborts the turn on an interrupt and reports the result.
  - Tests in `register.test.ts`. Also run `claude plugin validate --strict kcap/steering` and `claude plugin test kcap/steering`.
  - Commit: `Abort the turn when kcap interrupts a steered session`
- [ ] **C6. The desktop app.**
  - `PendingCardViewModel.OffersAnswers` follows the request:
    - on the server lane, its `TerminalOnly`, or the agent's `IsAttached` when an older server sends no flag;
    - on the local lane, always answerable.
  - The card shows "Also waiting at the terminal", and ends with "Answered at the terminal".
  - Interrupt follows `CanInterrupt`.
  - Tests in `RemoteSessionViewModelTests`:
    - `A_session_waiting_for_approval_shows_that_it_is_waiting_at_the_terminal` stays, for a record-only prompt;
    - new cases: the owner answers, the terminal answered, interrupt.
  - The same cases go in the chat tab's tests.
  - Commit: `Answer and interrupt a steered session from the desktop app`
- [ ] **Before each PR:**
  - the AOT publish check;
  - `bash scripts/check-duplication.sh`;
  - `scripts/check-comment-rules.sh`;
  - the `help-*.txt` files, if one describes what steering can do.

## Out of scope

- Answering a steered session's questions (`AskUserQuestion`) remotely. They keep the record-only path. This is a loose end.
- Steering on Linux, a macOS VM and Windows (AI-6366).
