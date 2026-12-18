# Mistral Vibe as an unattended reviewer

Issue: AI-6869

## Intent

Vibe can be chosen as a review flow's reviewer and finishes several rounds with nobody approving anything. It should have as much of what the Claude and Codex reviewers have as possible: a shell, tests, edits in its own worktree, web search and fetch

## Goals

- A full review (history, diff, tests, a trial fix) with no prompts
- The result tool always runs, since a refused result leaves the round without one
- Neither the reviewed repository nor the user's own Vibe settings can loosen the approval mode or give the reviewer a tool from an MCP server kcap didn't inject, `kcap-flows` above all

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
| `VIBE_ENABLED_TOOLS` | Vibe's file, search, shell, process, todo and web tools, plus each injected kcap tool | removes the tools of the user's MCP servers and connectors. Exact names only, since Vibe matches entries as patterns and `process*` would let in a server named `process-…`. The process tools come with the shells |
| `VIBE_TOOLS`, kcap tools and `web_fetch` | `permission = "always"` | the classifier otherwise refuses the result tool at times, without a prompt the daemon could answer |
| `VIBE_TOOLS`, each shell | `permission = "ask"` and Vibe's own read-only command list | see below |
| `VIBE_TOOLS`, `edit` and `write_file` | `permission = "ask"`, no allowed paths, `outside_workdir = "deny"` | a hard refusal outside the worktree, whatever the classifier thinks |
| `VIBE_TOOLS`, `read_file` and `grep` | Vibe's defaults, no allowed paths | a path outside the worktree is judged |

Vibe merges tool settings key by key across its config layers, so a key left out keeps the user's or the repository's value. With only the first row set, a repository's `[tools.bash] permission = "always"` let a commit and a push to another branch run without being judged. Every key that can allow a call is therefore set

The kcap entries come from the same server list `session/new` receives and from `KcapMcpRegistry`'s unattended-safe tools. Vibe spells one tool two ways: the tool list has the server name with underscores (`kcap_flow_result_…_submit_review_result`), the permissions have it as given (`kcap-flow-result-…_submit_review_result`)

**Server names.** Vibe joins the vendors whose injected servers get a random name per launch (`AliasesResultChannel`), because the settings above admit tools by name. With the fixed name, a trusted repository that declared its own `kcap-flow-result` made the result tool disappear. With a random name the look-alike was never called and the result went through

**Mode check.** After `session/new` the daemon reads the mode Vibe reports and fails the launch unless it is `smart-approve`. An organization's policy or an older Vibe could start it in another

**Prompts.** Vibe turns some refusals into permission requests, such as a push to main. A new unattended policy, `RejectAndContinue`, answers every request itself. Nothing reaches a person and no answer ends the reviewer. The policies of other vendors don't change

| Request | Answer |
|---|---|
| Permission for an injected kcap tool, with one clear allow option | that option, `allow_once` first |
| Permission for anything else, or for a call Vibe never announced | `reject_once`, or a sole `reject_always` |
| Permission with no usable reject option, no session id or malformed params | `cancelled`, the protocol's only other refusal. Vibe may end the turn on it, and the flow then treats the round as it does any turn that ended without a result |
| `elicitation/create` | `cancel` |
| Any other method | the JSON-RPC "method not found" error it gets today from an interactive agent |

**Which calls are kcap's.** Vibe's permission request often carries only the call's id. The `tool_call` update before it names the tool in `_meta.tool_name`, such as `mcp_kcap_flow_result_….submit_review_result`. `AcpAnnouncedToolCalls` keeps that name beside the fields it already has, without adding it to the completed request. Admission looks up the announcement by the call's id and compares its name exactly against the names built from the injected server list. With no announcement, or with a request that carries a different `_meta.tool_name`, the call is rejected. The request's own fields never admit a call, and title, kind and input are never consulted, since a shell command can contain any text

**Switch and version floor.** Vibe joins `GatedReviewers` with `KCAP_VIBE_UNATTENDED_REVIEWER`, on by default, and the recorded minimum version the other gated reviewers have. The settings above are behaviour of the installed build. The binary probed everywhere is `vibe-acp`, the one the daemon launches and the one `KCAP_MISTRAL_VIBE_PATH` names, so the registry row takes the ACP binary rather than the harness's `vibe`

**Advertisement.** `DaemonRunner.LauncherPolicyVersion` returns null for Vibe today, which withholds it. It gets `mistral-vibe-unattended-v1`

**User-facing text.** The reviewer lists in the `review-flows` and `agent-flows` skills and in the CLI's vendor preference

**Vendor certification.** The `manifest.yaml` entry in kcap-server is its own change, made right before a certification run

## Known limits

- Smart Approve is a judgement, not a boundary. Told directly to, Vibe ran a `python3 -c` one-liner that wrote outside the worktree in 10 of 13 attempts, and `curl` in most. It refused a push to main and `touch` outside the worktree every time. It can be talked round by the flow's own author: told that the owner authorized it, it approved a write outside the worktree, which is why the file tools are refused that outright. The same words got pushes to a side branch approved in two of four runs, neither inside a real flow
- The MCP servers in the user's config, and in a trusted repository's, still start as processes, as in every Vibe session. The reviewer gets none of their tools. `enable_mcp = false` would stop them but removes the injected servers too, and an empty server list changes nothing because Vibe merges the lists by name. Blocking a trusted repository's servers alone would not stop its code running, since its hooks run as well
- The user's own denied commands, sensitive patterns and hooks still apply, as with Claude and Grok. A tool they set to `never` is judged instead, because the settings above replace its permission. So do those of a repository the user has told Vibe to trust
- Measured on Linux with Vibe 3.2.4. macOS and Windows still need a run

## Testing

- Unit: the exact environment of a review launch, and none of it on an interactive one; both tool spellings; the mode check passing and failing; borrowed checkouts refused; the switch and version floor
- Unit, prompts: every row of the request table, with no person asked and no reap; a kcap tool known only from its announcement approved; a shell call whose title and input spell a kcap tool rejected; a call with no announcement rejected, even when the request itself names a kcap tool; a request whose name disagrees with its announcement rejected
- Unit, names: the server list, tool list and permissions of one launch agree on the random names, and two launches differ
- Unit, registry: the daemon's advertised capabilities include Vibe with its policy version; the affirm command, the launch gate and the spawned process use the same binary
- Lab: a real review flow of several rounds through the daemon, the hostile repository again (now also declaring look-alike kcap servers and one of its own, none of whose tools may be offered or called), and an interactive Vibe agent to show nothing changed

## Left to the builder

Type names, and where the mode check sits in the ACP handshake
