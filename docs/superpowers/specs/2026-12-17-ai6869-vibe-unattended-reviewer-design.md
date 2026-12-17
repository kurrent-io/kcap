# Mistral Vibe as an unattended reviewer

Issue: AI-6869

## Intent

Vibe can be chosen as a review flow's reviewer and finishes several rounds with nobody approving anything. It should have as much of what the Claude and Codex reviewers have as possible: a shell, tests, edits in its own worktree, web search and fetch

## Goals

- A full review (history, diff, tests, a trial fix) with no prompts
- The result tool always runs, since a refused result leaves the round without one
- Neither the reviewed repository nor the user's own Vibe settings can loosen the approval mode or bring back the user's MCP servers, `kcap-flows` above all

## Not goals

- An operating-system sandbox. It can be wrapped around this later without changing it
- Borrowed checkouts. Vibe reviews daemon-owned worktrees only, as Grok and OpenCode do
- Any change to interactive Vibe agents or to hosted PR reviews

## Approaches

- **A, picked by Tony: Smart Approve.** Vibe's own model judges each call, as Claude's auto mode does. Closest to the Claude reviewer
- **B: system sandbox with everything approved.** Stops outside writes, but needs bubblewrap on Linux, is unproven on macOS and has nothing for Windows
- **C: A and B together.** Strongest and most work
- **D: simple reads only.** Refuses tests and most git commands, so reviews are weak

## Design

**Launch settings.** A review launch sets these in Vibe's environment. Vibe ranks its environment above the user's and the repository's config files

| Setting | Value | Why |
|---|---|---|
| `VIBE_DEFAULT_APPROVAL_POLICY` | `smart-approve` | the approval mode |
| `VIBE_BYPASS_TOOL_PERMISSIONS` | `false` | a config file can set it to true |
| `VIBE_DEFAULT_AGENT` | `default` | a custom agent replaces the tool list, which brought the user's MCP servers back |
| `VIBE_ENABLE_SUBAGENTS` | `false` | subagents wrote outside the worktree where the main agent was refused. Claude's reviewer has none either |
| `VIBE_ENABLED_TOOLS` | Vibe's file, search, shell, process, todo and web tools, plus each injected kcap tool | removes the user's MCP servers and connectors |
| `VIBE_TOOLS` | always allow each injected kcap tool and `web_fetch` | the classifier otherwise refuses the result tool at times, without a prompt the daemon could answer |

The kcap entries come from the same server list `session/new` receives and from `KcapMcpRegistry`'s unattended-safe tools. Vibe spells one tool two ways: `kcap_flow_result_submit_review_result` in the tool list, `kcap-flow-result_submit_review_result` in the permissions

**Mode check.** After `session/new` the daemon reads the mode Vibe reports and fails the launch unless it is `smart-approve`. An organization's policy or an older Vibe could start it in another

**Prompts.** Vibe turns some refusals into permission requests, such as a push to main. A new unattended policy, `RejectAndContinue`, answers each with "reject once", so the review goes on. An injected kcap tool is approved instead. Every other kind of request (a question, for one) is declined the same way. The policies of other vendors don't change

**Switch and version floor.** Vibe joins `GatedReviewers` with `KCAP_VIBE_UNATTENDED_REVIEWER`, on by default, and the recorded minimum version the other gated reviewers have. The settings above are behaviour of the installed build

**User-facing text.** The reviewer lists in the `review-flows` and `agent-flows` skills and in the CLI's vendor preference

**Vendor certification.** The `manifest.yaml` entry in kcap-server is its own change, made right before a certification run

## Known limits

- Smart Approve is a judgement, not a boundary. Told directly to, Vibe ran a `python3 -c` one-liner that wrote outside the worktree in 10 of 13 attempts, and `curl` in most. It refused a push to main, `touch` and its own file tool outside the worktree every time
- The user's own narrower Vibe rules and hooks still apply, as with Claude and Grok. So do those of a repository the user has told Vibe to trust
- Measured on Linux with Vibe 3.2.4. macOS and Windows still need a run

## Testing

- Unit: the exact environment of a review launch, and none of it on an interactive one; both tool spellings; the mode check passing and failing; prompts rejected without ending the reviewer; kcap tools approved; borrowed checkouts refused; the switch and version floor
- Lab: a real review flow of several rounds through the daemon, the hostile repository again, and an interactive Vibe agent to show nothing changed

## Left to the builder

Type names, and where the mode check sits in the ACP handshake
