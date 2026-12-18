# C0 re-probe: ACP reconnect/resume identity facts (2026-08-04)

Re-run of the AI-689 C0 gate probe against all four registered ACP vendors, triggered by ACP v1
adding the optional `messageId` MAY on message chunks. Feeds
`docs/superpowers/specs/2026-08-04-ai1325-acp-reconnect-resume-design.md`; per-vendor conclusions
are baked into `AcpVendorDescriptor.SupportsReconnectResume`.

## Method

`acp_c0_probe.py --vendor {cursor|copilot|kiro|gemini}` — spawns the vendor's ACP server with the
production descriptor argv in a throwaway cwd, then:

1. `initialize` (protocol 1, no client fs/terminal) → capture `agentCapabilities.loadSession`.
2. `session/new {cwd, mcpServers: []}`; for Cursor, model selection mirroring
   `ConfigOptionModelSelector` (`session/set_config_option {configId: "model"}`).
3. Turn A and turn B: byte-identical prompts (occurrence-identity test); turn C: a shell tool call
   (auto-approving `session/request_permission` with the least-privilege allow option).
4. Turn D: a long turn, SIGKILLed mid-flight once chunks are streaming.
5. Fresh child, `initialize`, `session/load {sessionId, cwd, mcpServers: []}`; every frame tagged
   pre/post the load *response* (the barrier edge), plus a 3s trailer window; then one post-load
   prompt.

Every frame is captured (per-vendor `frames.jsonl` retained in the originating session's scratchpad;
the committed `*-summary.json` files carry the analysis: update kinds, per-kind key unions, id-field
values, live↔replay overlaps, interrupted-turn shape, barrier violations).

Two variants (same script, small deltas):

- **copilot-sleepkill** — the plain kill raced Copilot's fast counting turn (the first run's turn D
  completed before SIGKILL landed; its `interrupted_turn_replay_shape` datum reflects a *completed*
  turn). The variant's turn D runs `sleep 20 && echo …` and the kill fires 3s after the first
  `tool_call`, guaranteeing a mid-turn death. Note its summary's `interrupted_shape: absent` is a
  classifier artifact (the classifier greps the original turn-D marker text); the raw
  `replay user_chunks` in the same summary show the sleep-turn's user message **present**, followed
  by agent updates — Copilot persists the interrupted turn.
- **kiro-retry** — after Kiro's `session/load` refusal, retries at +15s and +45s to test whether the
  stale-owner lock clears with time.

## Results

| Fact | cursor 2026.07.23 | copilot 1.0.78 | kiro 2.16.0 | gemini 0.53.0 |
|---|---|---|---|---|
| `loadSession` advertised | yes | yes | yes | yes |
| `session/load` after SIGKILL | works | works | refused: `Session is active in another process (PID <dead>)` — identical at 0/15/60s (durable lock, not a liveness check) | refused: `No previous sessions found for this project` |
| `messageId` (any id-ish field) on live/replayed chunks | none | none | none | not analyzed (load refused; frames not archived — see below) |
| Replay granularity | coalesced: 3 user + 4 thought + 3 message chunks replay 77 live chunks | coalesced; includes one **empty** user chunk matching no turn | — | — |
| `toolCallId` live↔replay | rewritten to synthetic `replay-2-1` (overlap 0) | stable (`toolu_…`, overlap 2/2) | — | — |
| Interrupted turn in replay | **absent** (3 chunks had streamed pre-kill) | **present** (user + partial agent output) | — | — |
| Conversation updates after the load response | 0 (one `available_commands_update` trailer) | 0 (two `available_commands_update` trailers) | — | — |
| Post-load prompt | works | works | — | — |

Gemini extras: it **self-re-execs** (a second `gemini` node process with identical argv per launch —
a sandbox wrapper), so SIGKILLing the spawned pid orphans the real agent, which keeps the stdio
pipes open; the probe's asyncio teardown wedged on exactly that, which is why gemini has a run log
but no `summary.json`. Design consequence recorded in the spec: for Gemini, "spawned pid exited" ≠
"agent dead", and any kill must be process-tree-wide (the daemon's `AcpChildProcess` already kills
the tree; the probe did not).

## Re-probe: gemini 0.64.0 (2026-10-19)

Run with the process-group kill (`os.killpg`, which covers Gemini's self-re-exec) and Vertex auth
(`KCAP_PROBE_GCP_PROJECT` must name a project with billing enabled; location defaults to `global`).
Two runs, the same result; the second is archived as `gemini-0.64.0-summary.json`.

- **Crash persistence now works.** Turns A/B/C end `end_turn` with real output; after a mid-turn
  SIGKILL of the whole group, a fresh process's `session/load` succeeds and replays the history,
  and the post-load prompt works.
- **The barrier does not hold.** The `session/load` response arrives after the first replayed
  update; the rest of the replay follows it (`after_response_conversation`: 9 and 11, against 0 for
  Cursor and Copilot). gemini-cli's `loadSession` starts `streamHistory` without awaiting it —
  reported upstream as google-gemini/gemini-cli#29707, fix proposed in #29708.

So 0.64.0 fails the replay barrier. Reconnect is on for Gemini without a version floor, so on 0.64.0 a
reconnect writes the trailing replay into the transcript again (see the 0.70.0 re-probe below)

## Re-probe: gemini 0.70.0 (2026-11-23)

Same method as 0.64.0, run against a scratch install with its own `HOME`. Two runs, the same result; the
second is archived as `gemini-0.70.0-summary.json`

- After a mid-turn SIGKILL of the whole group, a fresh process's `session/load` succeeds and replays the
  history (6 user, 3 agent, 1 thought, 1 tool call), and the post-load prompt works
- **The barrier holds:** `after_response_conversation` is 0, the only trailer an `available_commands_update`
- The interrupted turn replays as its user message alone (`user_only`)

The fix is google-gemini/gemini-cli#30112, which awaits `streamHistory` before answering `session/load`. It
first shipped in 0.68.0; 0.67.0 still starts the replay without awaiting it

`SupportsReconnectResume` is true for Gemini, with no version floor. Known limitation: gemini-cli 0.68.0 and
later behave correctly, while 0.64 to 0.67 write the replay into the transcript a second time on reconnect

## Probe: mistral-vibe 3.0.1 (2026-11-04)

Run on Windows, where the kill is `taskkill /T /F` on the spawned `vibe-acp`; archived as
`mistral-vibe-3.0.1-summary.json`

- After a mid-turn kill, a fresh process's `session/load` succeeds, and the post-load prompt works
- **The barrier holds:** `after_response_conversation` is 0, the only trailer an `available_commands_update`. The
  reader marks the barrier when it records the load response, so an update it reads next is never counted as
  replay because the request had not resumed yet
- The interrupted turn replays as its user message alone (`user_only`), and the one tool call's
  `toolCallId` is the same live and replayed
- Unlike the four vendors above, Vibe sets `messageId` on user, thought and message chunks

`SupportsReconnectResume` is true for Mistral Vibe

## Re-probe: kiro 2.37.1 and 3.12.0 (2026-12-17)

The 2.16.0 refusal was a live owner, not a stale lock. `kiro-cli acp` runs the agent in a child process that
holds the session lock, and the original probe killed only the wrapper. Upstream: kirodotdev/Kiro#10666, fixed
in 3.12.0

3.12.0 runs `acp` on its v3 engine by default, and on v2 with `--agent-engine v2` or a v2-only flag such as
`--trust-tools`, so both were probed

| Build | Engine | Kill | Load | Conversation updates after the response | Post-load prompt | Interrupted turn in replay |
|---|---|---|---|---|---|---|
| 3.12.0 | v3 | process group | works | 0 | works | present |
| 3.12.0 | v3 | wrapper only | works | 0 | works | present |
| 3.12.0 | v2 | process group | works | 0 | works | absent |
| 3.12.0 | v2 | wrapper only | works | 0 | works | absent |
| 2.37.1 | default | process group | works | 0 | works | absent |

- v3 replays each turn's credits (`turn_completion`) before the load response, so suppression drops them.
  Only `context_usage`, `focus_update`, commands and config options follow it
- The wrapper-only kill was not run on 2.37.1. On 2.24.0 the orphaned child kept the lock for as long as its
  stdin stayed open

`SupportsReconnectResume` is true for Kiro with no version floor: the daemon kills the whole tree and confirms
it gone before `session/load`, which is enough on 2.37.1 too. The committed summaries omit `load_response` and
the capabilities' `_meta`, which list the user's own agents and paths

## Conclusions

1. No vendor implements the `messageId` MAY → the streaming-preserving per-envelope dedup (AI-689
   C3(a)) remains impossible; Cursor's synthetic replay tool ids close it doubly.
2. The `session/load` response is a reliable closed-world replay barrier for every capable vendor
   (spec MUST, measured to hold; only non-conversation trailers follow)
3. Cursor + Copilot are resume-capable across a hard child death. Capability gating must be probe-verified
   per vendor, never inferred from the `loadSession` advertisement. Gemini became capable in 0.68.0, and Kiro
   is capable once its whole tree is killed (see their re-probes above)
4. An interrupted turn's replay shape differs by vendor (Cursor drops it; Copilot persists it) —
   consistent with the spec's rule that the interrupted-turn disposition keys on local send facts
   only, never on replay content.
