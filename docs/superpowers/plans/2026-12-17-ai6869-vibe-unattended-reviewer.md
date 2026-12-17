# Mistral Vibe unattended reviewer: implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task by task. Steps use checkbox (`- [ ]`) syntax for tracking

**Goal:** Vibe runs as a review flow's unattended reviewer under Smart Approve

**Architecture:** The daemon's ACP descriptor for Vibe becomes unattended-capable. Its review launch is shaped by environment variables, its starting mode is checked after `session/new`, and a new bridge policy answers every prompt itself

**Tech stack:** .NET 10, TUnit, the kcap daemon's ACP runtime

**Spec:** [the design](../specs/2026-12-17-ai6869-vibe-unattended-reviewer-design.md)

## Global constraints

- Interactive Vibe agents, hosted PR reviews and every other vendor's policy stay as they are
- The kcap names in the tool list, the permissions and the admission set come from the list `session/new` receives and from `KcapMcpRegistry`
- Switch `KCAP_VIBE_UNATTENDED_REVIEWER`, on by default. Policy version `mistral-vibe-unattended-v1`. Binary `vibe-acp`
- Run tests by method or class only, with `--treenode-filter`. READMEs are off limits

## Review focus

- The daemon's own environment already holds a looser `VIBE_*` value: the launch's value wins (task 1)
- A later `tool_call_update` without a name: the announced name stays (task 2)
- Two offered options share an id: never an allow (task 2)
- `session/new` reports no mode at all: the launch fails and says so (task 3)
- The user points `KCAP_MISTRAL_VIBE_PATH` at another install: affirm, gate and spawn all use it (task 4)

### Task 1: The review launch's environment and names

**Files:** create `src/Capacitor.Cli.Daemon/Harness/MistralVibe/MistralVibeReviewerLaunch.cs`, `src/Capacitor.Cli.Daemon/Acp/InjectedReviewTools.cs`; modify `KiroReviewerTrustList.cs`, `AcpHostedAgentRuntimeFactory.cs`; test `Harness/MistralVibe/MistralVibeReviewerLaunchTests.cs`

**Produces:**
- `InjectedReviewTools.Find(AcpMcpServerSpec server, LaunchIdentity identity) : IReadOnlyList<string>?`, the safe tools of one injected server, null for a server the registry doesn't know. Kiro's private mapping moves here
- `MistralVibeReviewerLaunch.Environment(IReadOnlyList<AcpMcpServerSpec>, LaunchIdentity) : IReadOnlyDictionary<string, string>`
- `MistralVibeReviewerLaunch.AdmittedFor(IReadOnlyList<AcpMcpServerSpec>, LaunchIdentity) : IReadOnlySet<string>`, entries such as `mcp_kcap_flow_result_<id>.submit_review_result`
- `MistralVibeReviewerLaunch.Mode = "smart-approve"`

- [ ] Tests: the exact six variables and their values for a launch with `kcap-sessions` allowed; the tool list, permissions and admitted names agree on the launch's random names; two identities differ; an unknown server throws `mistral_vibe_reviewer_unknown_server`; an interactive launch gets none of them; a review launch overrides inherited values
- [ ] See them fail, implement, see them pass, commit

### Task 2: Prompts

**Files:** modify `AcpVendorDescriptor.cs` (enum and check), `UnattendedToolAdmitter.cs`, `AcpAnnouncedToolCalls.cs`, `AcpInteractionBridge.cs`, `AcpHostedAgentRuntime.cs`; test `AcpAnnouncedToolCallsTests.cs`, `AcpInteractionBridgeTests.cs`

**Produces:**
- `AcpUnattendedInteractionPolicy.RejectAndContinue`, which requires a `ToolAdmitter` and `CompletesPermissionToolCall`
- `AcpAnnouncedToolCalls.ToolNameOf(string toolCallId) : string?`
- Bridge parameter `Func<string, string?>? announcedToolName`
- `UnattendedToolAdmitter.IsAdmitted` becomes nullable: null when a vendor is admitted by its announced name

- [ ] Tests: each row of the design's request table, asserting the answer, no person asked and no reap; admitted only through the announcement; rejected for a look-alike title and input, for no announcement even when the request names the tool, and for a disagreeing request
- [ ] See them fail, implement, see them pass, commit

### Task 3: Mode check

**Files:** modify `AcpVendorDescriptor.cs` (`string? UnattendedSessionMode`), `AcpHostedAgentRuntime.cs` (parameter `string? requiredSessionMode`, checked right after the session opens and before any prompt), `AcpHostedAgentRuntimeFactory.cs`; test `AcpHostedAgentRuntimeTests.cs`

- [ ] Tests: right mode starts; another mode and a missing mode throw `acp_session_mode_mismatch` and send no prompt
- [ ] See them fail, implement, see them pass, commit

### Task 4: Gate, switch, advertisement and text

**Files:** create `MistralVibeReviewerCapability.cs`, `MistralVibeReviewerDecision.cs`; modify `GatedReviewers.cs`, `DaemonConfig.cs` (`MistralVibeUnattendedReviewerEnabled`), `DaemonRunner.cs` (consent, floor, policy version), `AcpHostedAgentRuntimeFactory.cs` (`AliasesResultChannel`, `ReviewerRefusal`), the Vibe descriptor, `ReviewerVendors.cs`, the two skills; tests beside each

- [ ] Tests: the gate ladder; the advertised capability with its policy version; the registry row's binary equals the daemon's default; the switch clears only Vibe's flag; borrowed work refused; the vendor text lists Vibe
- [ ] See them fail, implement, see them pass, commit

### Task 5: Lab

- [ ] Build this worktree, push to `vibelin`, `lab check`
- [ ] A review flow with `vendor: mistral-vibe` through at least two rounds to a result, no approvals
- [ ] The same on a trusted hostile repository: config, agent, hooks, look-alike servers
- [ ] An interactive Vibe agent: prompts still reach a person, the user's servers still there
- [ ] The switch off withholds Vibe with its reason
