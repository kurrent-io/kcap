# Claude Agent SDK hosting probe — 2026-12-12

**Subject:** `@anthropic-ai/claude-agent-sdk` 0.3.346 (TypeScript, Node 26.15), driving Claude Code
2.1.311 from `/opt/homebrew/bin/claude`, on macOS (Darwin 27.2), signed in with the local plan login.
No `ANTHROPIC_*` variable was set, so the CLI used its stored login. The probe ran from inside a
Claude Code session, so the spawned CLI inherited that session's `CLAUDE_CODE_*` environment; a
daemon-launched child will differ there.

**Drivers:** `probe.mjs <empty-dir> [prompt]` runs one query. It spawns the real binary through
`spawnClaudeCodeProcess`, which logs every stdin and stdout line to `wire.log`, and writes what the SDK
yields to `messages.ndjson`. Both files are gitignored because they hold session content. Two
runs: the default `echo` prompt, and the default file-writing prompt, which is the one that reaches
the permission callback.

## 1. Launch

The SDK spawns:

```
claude --output-format stream-json --verbose --input-format stream-json --max-turns=4 \
       --permission-prompt-tool=stdio --permission-mode=default
```

It passes no prompt on argv. Everything goes over stdin: the first frame is a `control_request` with
`subtype: initialize`, then the user turn as a `{"type":"user",...}` line. So the CLI takes its
prompt over the wire, which is what our PTY launch does by pasting into the composer.

## 2. Control protocol

- `initialize` returns `control_response` with `success`, and a `commands` list (skills and
  built-ins).
- The session then emits `system` `init` (with `cwd`, `session_id` and `tools`), `assistant`, `user`
  and `result` messages. Two `system` hook frames also appear before `init`, so SessionStart-style
  hooks run in this path.
- Permissions: for a write, the CLI sent a stdout `control_request` with `subtype: can_use_tool`,
  `tool_name: Bash`, the full `input` and a `permission_suggestions` list. The SDK called our
  `canUseTool`, and we answered with a stdin `control_response` carrying `behavior: "allow"` and
  `updatedInput`. The turn then finished `end_turn`.
- A read-only `echo` was not sent to `canUseTool` at all. Claude Code allows it without asking, so
  the permission path only fires for commands it would ask about.

## 3. Auth and accounting

- With no API key in the environment, the turn ran. The `rate_limit_event` names a `seven_day`
  window with `utilization` (0.17 in the run that was checked), and `overageStatus: rejected`. That
  is plan-limit accounting, not Console billing.
- `result` reports `total_cost_usd`. That value is an estimate, and the probe did not check it
  against a bill.
- No `apiKeySource` field appears in the init frame, so the wire does not name the auth mode. The
  rate-limit window is the evidence we have.

## 4. Transcript

The session was written to
`~/.claude/projects/<cwd with every non-alphanumeric character replaced by "-">/<session_id>.jsonl`,
the path the recorder already watches. The first run's `session_id` matched its transcript file name.

## 5. What this means for the design

- The protocol is what the SDK speaks. A native C# client needs the frames we saw: `initialize`,
  the user turn on stdin, `can_use_tool` on stdout with a `control_response` on stdin, and
  `result`. This probe covers those and nothing else (no interrupt, no model change, no MCP).
- Permissions can be answered on the protocol, so the PreToolUse seam is not the only place to decide.
  Hooks still ran here, so kcap's hook path is not bypassed by using the SDK.
- Plan-login use ran end to end on a personal machine. The terms page still does not settle
  third-party or hosted use. The hosted case still waits on that answer, so it should use an API key.
- Transcripts land where the recorder already reads, so recording should work unchanged. This run
  does not prove it against the recorder's own parser.

## Not covered

- Interrupt, mid-turn input, model switch, MCP servers, resume, and a daemon-launched child outside a
  Claude Code session environment.
- Windows, and the API-key path.
- Whether an unanswered `can_use_tool` parks the turn indefinitely. This matters for the daemon's
  consent and policy flow.

## 6. What the SDK leaves to the CLI

The SDK spawns the CLI, so the harness is the CLI's, selected by options. `harness-check.mjs <cwd>
<variant>` ran against a `CLAUDE.md` in the working directory that names a secret word:

| Variant | Secret word | Tools | Skills | MCP servers | Plugins |
|---|---|---|---|---|---|
| `default` (no `systemPrompt`, `settingSources` omitted) | PLUM | 137 | 51 | plugin and claude.ai servers | kcap, builtin |
| `preset` (`systemPrompt: {type:'preset', preset:'claude_code'}`) | PLUM | 137 | 51 | same | same |
| `isolated` (`settingSources: []`) | none | 27 | 19 | none | builtin only |

- With default options the CLI loads CLAUDE.md, user and project settings, plugins, MCP servers, skills
  and hooks, the same set the PTY launch gets. The init frame also reports an auto-memory path under
  `~/.claude/projects/<cwd>/memory/`.
- `settingSources: []` removes all of that. An isolated runtime would have no CLAUDE.md, no kcap MCP
  servers and no hooks.
- The probe's `initialize` carried `systemPrompt: [""]` when none was given. The behavior matched the
  explicit `claude_code` preset, but this run does not show the prompt text. Our runtime should set the
  preset explicitly rather than rely on the default.
