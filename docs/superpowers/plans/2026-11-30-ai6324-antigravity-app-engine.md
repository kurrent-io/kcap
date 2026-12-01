# Hosted Antigravity on the desktop app's engine — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A macOS daemon with the Antigravity desktop app but no `agy` advertises Antigravity and runs hosted agents and review-flow reviewers on the app's bundled `language_server`, with the same behaviour the `agy` route gives.

**Architecture:** A composite `IHostedAgentRuntimeFactory` for vendor `antigravity` (the Codex composite is the precedent) keeps today's `agy` factory and routes to a new app-engine factory only when `agy` does not resolve. The app-engine runtime starts one `language_server` per agent under the same isolated launch home the `agy` route builds, drives it over its loopback Connect-JSON API, translates its step stream into `AcpEventEnvelope`s, and answers its permission prompts itself.

**Tech Stack:** .NET 10, AOT (`PublishAot`, `TrimMode=full`), `HttpClient` over loopback, `JsonDocument`/`Utf8JsonWriter` (no serializer context), TUnit.

**Spec:** Linear AI-6324 — the spike comments (parity table, request shapes, decisions of 2026-11-30) and the kcap page "Hosted Antigravity without agy" (https://kurrent.kcap.ai/pages/d0569dd17d9849a48143d4126faf4a40). Spike harness: `antigravity_ls_parity.py` attached to that page.

## Global Constraints

- `agy` first: the app engine is used only when `config.AntigravityPath` does not resolve and the app is installed
- macOS only in this change: the engine finder returns null on every other OS
- No version allowlist: an engine that misbehaves fails the launch with code `antigravity_app_engine_unsupported` and full details (consumed by the support-button plan)
- Engine flags, verbatim: `--standalone --override_ide_name antigravity --subclient_type hub --override_ide_version <app version> --override_user_agent_name antigravity --https_server_port 0 --http_server_port <free port> --csrf_token <random> --gemini_dir <home>/.gemini --exit_on_stdin_close --api_server_url https://generativelanguage.googleapis.com --cloud_code_endpoint https://daily-cloudcode-pa.googleapis.com`
- CSRF header: `x-codeium-csrf-token`. RPC base: `http://127.0.0.1:<port>/exa.language_server_pb.LanguageServerService/<Method>`, `Content-Type: application/json`; streaming uses `application/connect+json` 5-byte envelopes
- Hosted preset `AGENT_PERMISSION_PRESET_TURBO`; reviewer preset `AGENT_PERMISSION_PRESET_REQUEST_REVIEW` with `globalPermissionGrants.allow` = `AntigravityReviewerPermissions.AllowRulesFor(injected)`. Never `DEFAULT`
- Startup: `GetStatus` answers → `GetAuthStatus.authResult.hasValidAuth` → `GetCascadeModelConfigData` non-empty → settle 3 s → every injected MCP server listed with tools in `GetMcpServerStates` (bounded 15 s) → `StartCascade`
- Containment equals the `agy` route: same launch home (`CreateLaunchHome`), `RedirectUserDirectories`, keychain link, `HostedLaunchMarkers`, `KCAP_DAEMON_ID`/`KCAP_DAEMON_EPOCH`; teardown kills the engine's process tree (`ProcessTree.Kill`) — `--exit_on_stdin_close` alone left a command alive in 1 of 2 spike runs
- No Linear ids in `.cs` files; kcap-cli READMEs untouched; comments follow kcap-server AGENTS.md rules

## Review Focus

1. **The app updates while an agent runs** — the engine keeps running from the old bundle; a new launch picks the new one. Expect no crash on the running agent (Task 6 test: binary path captured at start)
2. **App installed, user never signed in** — `hasValidAuth` absent → launch fails fast with `antigravity_app_engine_auth_unavailable` telling the user to sign in to the Antigravity app, not a 120 s timeout (Task 6 test)
3. **A permission prompt for something not on the reviewer allowlist** — denied, turn completes; never hangs the review (Task 5 test)
4. **Port collision / engine dies at boot** — process exits before `GetStatus` answers → fails with the engine log tail in the details (Task 3 test)
5. **Daemon killed mid-turn** — the next daemon's `OrphanReaper` record pass kills the engine tree via its pid record (Task 7 test: pid record written for the engine pid)

---

### Task 1: Find the app engine

**Files:**
- Create: `src/Capacitor.Cli.Core/Harness/Antigravity/AntigravityAppEngine.cs`
- Modify: `src/Capacitor.Cli.Core/Harness/Antigravity/AntigravityHarness.cs` (no `BundledCli`: the engine is not a CLI; leave `Signals` alone)
- Test: `test/Capacitor.Cli.Core.Tests.Unit/Harness/Antigravity/AntigravityAppEngineTests.cs`

**Interfaces:**
- Produces: `public sealed record AntigravityAppEngine(string BinaryPath, string AppVersion)` and `public static AntigravityAppEngine? Find(DesktopAppProbe apps, bool? macHost = null)`

- [ ] **Step 1: Failing tests** — `Finds_the_engine_inside_Antigravity_app` (temp dir with `Antigravity.app/Contents/Resources/bin/language_server` executable and `Contents/Info.plist` holding `CFBundleShortVersionString` `2.35.1` → `BinaryPath` ends with `bin/language_server`, `AppVersion == "2.35.1"`); `Returns_null_without_the_binary`; `Returns_null_off_macOS` (`macHost: false`); `Unknown_version_when_plist_unreadable` (`AppVersion == "unknown"`)
- [ ] **Step 2: Run** `dotnet run --project test/Capacitor.Cli.Core.Tests.Unit -- --treenode-filter "/*/*/AntigravityAppEngineTests/*"` → FAIL (type missing)
- [ ] **Step 3: Implement** — walk `apps.Directories("Antigravity.app")`; version via a regex over the plist XML (`<key>CFBundleShortVersionString</key>\s*<string>([^<]+)</string>`), no plist library
- [ ] **Step 4: Run** → PASS
- [ ] **Step 5: Commit** `Find the Antigravity app's bundled engine`

### Task 2: Engine client

**Files:**
- Create: `src/Capacitor.Cli.Daemon/Harness/Antigravity/Engine/ILanguageServerClient.cs`, `LanguageServerClient.cs`, `LanguageServerRpcException.cs`
- Test: `test/Capacitor.Cli.Daemon.Tests.Unit/Harness/Antigravity/Engine/LanguageServerClientTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  internal interface ILanguageServerClient {
      Task<JsonElement> CallAsync(string method, JsonElement body, CancellationToken ct);
      IAsyncEnumerable<JsonElement> StreamAsync(string method, JsonElement body, CancellationToken ct);
  }
  internal sealed class LanguageServerClient(HttpClient http, int port, string csrf) : ILanguageServerClient
  internal sealed class LanguageServerRpcException(string method, int status, string body) : Exception  // Method, Status, Body (body capped at 2 KB)
  ```
- Typed helpers as static extension methods in `LanguageServerClient.cs`: `GetAuthStatusAsync → bool`, `GetModelCatalogAsync → IReadOnlyList<(string Label, string ModelId)>`, `GetMcpServersWithToolsAsync → IReadOnlySet<string>`, `StartCascadeAsync(string workspaceUri) → string cascadeId`, `SendAsync(string cascadeId, string text, string modelId)`, `AnswerPermissionAsync(string cascadeId, uint stepIndex, bool allow, string? denyInstruction)` (reads `trajectoryId` via `GetCascadeTrajectory`), `CancelAsync(string cascadeId)` (`killBackgroundTasks: true`)

- [ ] **Step 1: Failing tests** with a fake `HttpMessageHandler` (`HandlerFactory`/`CountingHandler` pattern): `Sends_csrf_header_and_json`; `Non_200_throws_rpc_exception_with_method_status_body`; `Stream_decodes_connect_envelopes_and_stops_at_end_frame` (frames: flag 0 `{"a":1}`, flag 0 `{"a":2}`, flag 2 `{}` → two elements); `Stream_end_frame_with_error_throws`; `StartCascade_sends_SDK_source_and_workspace` (body has `"source":"CORTEX_TRAJECTORY_SOURCE_SDK"`)
- [ ] **Step 2: Run** `--treenode-filter "/*/*/LanguageServerClientTests/*"` → FAIL
- [ ] **Step 3: Implement** — bodies built with `Utf8JsonWriter`, responses parsed with `JsonDocument` and `.Clone()`d; streaming reads with `HttpCompletionOption.ResponseHeadersRead`
- [ ] **Step 4: Run** → PASS
- [ ] **Step 5: Commit** `Add a client for the Antigravity engine's local API`

### Task 3: Engine process and startup handshake

**Files:**
- Create: `src/Capacitor.Cli.Daemon/Harness/Antigravity/Engine/ILanguageServerProcess.cs`, `LanguageServerProcess.cs`, `LanguageServerStartup.cs`, `AppEngineLaunchException.cs`
- Test: `test/Capacitor.Cli.Daemon.Tests.Unit/Harness/Antigravity/Engine/LanguageServerStartupTests.cs`

**Interfaces:**
- Consumes: `ILanguageServerClient` (Task 2), `AntigravityAppEngine` (Task 1), `AntigravityHostedAgentRuntimeFactory.RedirectUserDirectories`, `HostedLaunchMarkers.Apply`
- Produces:
  ```csharp
  internal interface ILanguageServerProcess : IAsyncDisposable { int Pid { get; } bool HasExited { get; } int? ExitCode { get; } string LogTail(int maxBytes); Task TerminateAsync(TimeSpan? timeout = null); }
  internal static class LanguageServerStartup {
      internal static readonly TimeSpan FreshFolderSettle = TimeSpan.FromSeconds(3);
      internal static Task WaitReadyAsync(ILanguageServerProcess proc, ILanguageServerClient client, IReadOnlyCollection<string> mcpServers, TimeProvider time, TimeSpan deadline, CancellationToken ct);
  }
  internal sealed class AppEngineLaunchException(string code, string summary, string details) : InvalidOperationException($"{code}: {summary}")  // Code, Details
  ```
- `LanguageServerProcess.Start(AntigravityAppEngine engine, string home, int port, string csrf, IDictionary<string,string?> env)`: stdin piped and held open (closing it stops the engine), stdout+stderr appended to `<home>/engine.log`; `TerminateAsync` = `ProcessTree.Kill`
- Codes: `antigravity_app_engine_exited` (process gone before ready; details = exit code + `LogTail(8192)`), `antigravity_app_engine_auth_unavailable` (summary: "Antigravity is installed but not signed in on this machine. Open the Antigravity app and sign in, then start the agent again"), `antigravity_app_engine_unsupported` (any `LanguageServerRpcException` during startup, or catalog empty at deadline; details = app version, method, status, body, log tail), `antigravity_app_engine_mcp_timeout` (listed server missing at 15 s; details = expected vs present)

- [ ] **Step 1: Failing tests** (fake client + fake process): `Waits_for_catalog_then_settles_three_seconds` (FakeTimeProvider: `StartCascade` not reachable before settle elapses); `No_auth_throws_auth_unavailable`; `Process_exit_throws_exited_with_log_tail`; `Rpc_404_throws_unsupported_with_method_and_body`; `Waits_for_every_injected_mcp_server`; `Missing_mcp_server_times_out_with_names`
- [ ] **Step 2: Run** `--treenode-filter "/*/*/LanguageServerStartupTests/*"` → FAIL
- [ ] **Step 3: Implement** — poll every 250 ms on `time`; the 3 s settle comment keeps the measurement ("a turn sent sooner on a brand-new data folder stalled with no error; 3 s cured every spike run") without dates
- [ ] **Step 4: Run** → PASS
- [ ] **Step 5: Commit** `Start the Antigravity engine and wait until it can take a turn`

### Task 4: Step stream → transcript envelopes

**Files:**
- Create: `src/Capacitor.Cli.Daemon/Harness/Antigravity/Engine/EngineStepTranslator.cs`
- Test: `test/Capacitor.Cli.Daemon.Tests.Unit/Harness/Antigravity/Engine/EngineStepTranslatorTests.cs`, fixtures `…/Engine/Fixtures/stream-hosted.jsonl`, `stream-review.jsonl` (spike frames, paths replaced by `/work`)

**Interfaces:**
- Consumes: `AcpEventEnvelope`, `AcpEventKind`, `AntigravityToolNames.Translate`
- Produces:
  ```csharp
  internal sealed class EngineStepTranslator(string? model) {
      IReadOnlyList<AcpEventEnvelope> Apply(JsonElement update);      // one StreamAgentStateUpdates frame's "update"
      IReadOnlyList<PendingPermission> PendingPermissions { get; }      // steps now WAITING with requestedInteraction.permission
      string? RunStatus { get; }                                        // update.status, e.g. CASCADE_RUN_STATUS_IDLE
  }
  internal sealed record PendingPermission(uint StepIndex, string Action, string Target);
  ```
- Mapping, keyed by step index from `mainTrajectoryUpdate.stepsUpdate.indices` (emit each once, when its status first reaches DONE/ERROR/CANCELED): `PLANNER_RESPONSE` → `AssistantText(response)` (skip empty) and `ToolCall` per `toolCalls[]`; tool steps (`RUN_COMMAND`, `VIEW_FILE`, `CODE_ACTION`, `MCP_TOOL`, `GENERIC`) → `ToolResult(ToolCallId = metadata.toolCall.id, result text, ToolIsError = status ERROR)`; `ERROR_MESSAGE` → `AssistantText` of `error.userErrorMessage` with `ToolIsError` unset; `generatorMetadatas[].chatModel.usage` → `Usage` (input, cacheRead, output tokens) once per `responseId`

- [ ] **Step 1: Failing tests** over the fixtures: `Hosted_fixture_yields_text_tool_calls_results_and_usage_in_order`; `Each_step_emitted_once_despite_repeated_frames`; `Review_fixture_surfaces_waiting_command_permission`; `Error_step_becomes_visible_text`; `Idle_status_read_from_update`
- [ ] **Step 2: Run** `--treenode-filter "/*/*/EngineStepTranslatorTests/*"` → FAIL
- [ ] **Step 3: Implement**
- [ ] **Step 4: Run** → PASS
- [ ] **Step 5: Commit** `Translate the Antigravity engine's step stream into transcript events`

### Task 5: App-engine runtime

**Files:**
- Create: `src/Capacitor.Cli.Daemon/Harness/Antigravity/Engine/AntigravityEngineRuntime.cs`, `EnginePermissionPolicy.cs`
- Test: `test/Capacitor.Cli.Daemon.Tests.Unit/Harness/Antigravity/Engine/AntigravityEngineRuntimeTests.cs`, `EnginePermissionPolicyTests.cs`, fakes in `EngineFakes.cs`

**Interfaces:**
- Consumes: Tasks 2–4
- Produces:
  ```csharp
  internal sealed record EnginePermissionPolicy(bool AllowAll, IReadOnlySet<string> AllowRules) {
      bool Allows(PendingPermission p);   // AllowAll, or $"{p.Action}({p.Target})" in AllowRules
  }
  internal sealed class AntigravityEngineRuntime : IHostedAgentRuntime, IAcpTranscriptSource
      // ctor(ILanguageServerProcess proc, ILanguageServerClient client, string cascadeId, string modelId, string? model,
      //      string cwd, EnginePermissionPolicy policy, ILogger logger, TimeProvider time, Action? onDisposed, TranscriptJournal? journal)
  ```
- Behaviour: `Vendor => "antigravity"`, `EmitsTerminalOutput => false`, `Pid => proc.Pid`, `AcpSessionId => cascadeId`; on construction emit `SessionStarted(cwd, model, RawSessionId: cascadeId)` and open one `StreamAsync("StreamAgentStateUpdates", {conversationId, subscriberId: "kcap"})` loop that feeds the translator and answers every new `PendingPermission` (allow if `policy.Allows`, else deny with `"Not permitted for this agent."`); user input → `BuildUserMessage` envelope (with `DispatchId`) + `SendAsync`; `WaitForTurnIdleAsync` completes on `RunStatus` IDLE after a RUNNING; `TerminateAsync` = `CancelAsync` (best effort, 2 s) then `proc.TerminateAsync`; `HasExited` = process exited or terminated; `SendRawInputAsync` throws `NotSupportedException`, special keys/resize/graceful stop are no-ops (as the `agy` runtime)

- [ ] **Step 1: Failing tests**: `Policy_allow_all_allows_commands`; `Policy_rules_allow_listed_mcp_and_deny_command`; `Hosted_turn_forwards_user_message_then_assistant_text`; `Reviewer_denies_unlisted_permission_and_turn_settles`; `Allowed_mcp_permission_is_answered_allow`; `Terminate_cancels_then_kills_process_tree`; `Stream_drop_with_process_alive_reconnects_once` 
- [ ] **Step 2: Run** `--treenode-filter "/*/*/AntigravityEngineRuntimeTests/*"` (and the policy class) → FAIL
- [ ] **Step 3: Implement**
- [ ] **Step 4: Run** → PASS
- [ ] **Step 5: Commit** `Run hosted Antigravity agents on the app's engine`

### Task 6: App-engine factory

**Files:**
- Create: `src/Capacitor.Cli.Daemon/Harness/Antigravity/Engine/AntigravityEngineRuntimeFactory.cs`, `EngineModelCatalog.cs`
- Test: `test/Capacitor.Cli.Daemon.Tests.Unit/Harness/Antigravity/Engine/AntigravityEngineLaunchTests.cs`, `EngineModelCatalogTests.cs`

**Interfaces:**
- Consumes: Tasks 1–5; `AntigravityHostedAgentRuntimeFactory.CreateLaunchHome`, `ResolveModel`, `BuildReviewFlowMcp` (make `internal static`), `ReviewerStateDir`
- Produces:
  ```csharp
  internal sealed class AntigravityEngineRuntimeFactory(DaemonConfig config, ILoggerFactory loggers, TimeProvider time,
      Func<AntigravityAppEngine?> findEngine, Func<AntigravityAppEngine, string, int, string, IDictionary<string,string?>, ILanguageServerProcess>? startProcess = null,
      Func<int, string, ILanguageServerClient>? clientFor = null) : IHostedAgentRuntimeFactory
  internal static class EngineModelCatalog {
      static string SlugFor(string label);                                      // "Gemini 4 Carbon (Medium)" → "gemini-4-carbon-medium"; "Orchestrator" → "gemini-pro-orchestrator"
      static string? ModelIdFor(IReadOnlyList<(string Label, string ModelId)> catalog, string? slug, string? effort);
  }
  ```
- `StartAsync`: same refusals as the `agy` factory except the binary/version ones (no `ReviewerVersionStore` for the engine); `CreateLaunchHome` (reused verbatim, so `mcp_config.json` lands at `<home>/.gemini/config/mcp_config.json`); write `<home>/.gemini/config/config.json` (`userSettings`: `permissionGrantsV2Migrated: true`, `permissionPreset`, and for reviewers `globalPermissionGrants.allow`); start process + `WaitReadyAsync`; map model: `ResolveModel` slug + `ctx.Effort` → `ModelIdFor`, unknown slug → `antigravity_app_engine_unknown_model` listing valid slugs, null slug → catalog default `defaultOverrideModelConfig`; `StartCascadeAsync(worktree URI)` or `ctx.ResumeSessionId` as the cascade id; first prompt via `SendUserInputAsync`; any failure → dispose process + home, throw (`AppEngineLaunchException` passes through)
- `ProbeModelsAsync`: start an engine in a throwaway home under `CliModelListProbe.DirectoryFor(stateDir, "antigravity")`, read the catalog, kill it; returns `VendorModelOption(SlugFor(label), label)`
- `IsAvailable() => findEngine() is not null`; `CliPath => findEngine()?.BinaryPath ?? ""`; `SupportsRestartResume(_) => true`; `ReviewFlowRedirectsHome => true`; `DescribeUnattendedSupport()` → supported iff `config.AntigravityUnattendedReviewerEnabled`

- [ ] **Step 1: Failing tests**: `SlugFor_matches_agy_models_output` (table of the 25 spike labels → agy slugs); `Effort_picks_the_variant`; `Unknown_slug_fails_with_valid_choices`; `Hosted_launch_writes_turbo_config`; `Reviewer_launch_writes_request_review_and_allow_rules`; `Not_signed_in_fails_fast` (Review Focus 2); `Engine_path_captured_at_launch` (Review Focus 1: a later `findEngine` change does not affect a running runtime); `Resume_reuses_the_conversation_id`
- [ ] **Step 2: Run** `--treenode-filter "/*/*/AntigravityEngine*/*"` and `EngineModelCatalogTests` → FAIL
- [ ] **Step 3: Implement**
- [ ] **Step 4: Run** → PASS
- [ ] **Step 5: Commit** `Launch Antigravity agents on the app engine when agy is missing`

### Task 7: Route agy first, register, advertise

**Files:**
- Create: `src/Capacitor.Cli.Daemon/Harness/Antigravity/AntigravityRuntimeRouter.cs`
- Modify: `src/Capacitor.Cli.Daemon/DaemonRunner.cs:557-566` (register the router instead of the bare `agy` factory), `src/Capacitor.Cli.Daemon/Services/AgentOrchestrator.cs:3674-3678` (pid-record callbacks also for `AntigravityEngineRuntime`: record `runtime.Pid` once)
- Test: `test/Capacitor.Cli.Daemon.Tests.Unit/Harness/Antigravity/AntigravityRuntimeRouterTests.cs`, extend `DaemonRunnerAntigravityFloorTests.cs`

**Interfaces:**
- Produces: `internal sealed class AntigravityRuntimeRouter(AntigravityHostedAgentRuntimeFactory agy, AntigravityEngineRuntimeFactory engine) : IHostedAgentRuntimeFactory` — every member delegates to `agy` when `agy.IsAvailable()`, else to `engine`; `IsAvailable() => agy.IsAvailable() || engine.IsAvailable()`

- [ ] **Step 1: Failing tests**: `Agy_present_routes_to_agy_even_with_app`; `Agy_missing_app_present_routes_to_engine`; `Neither_is_unavailable`; `Advertised_vendors_include_antigravity_with_app_only` (DaemonRunner `SupportedVendors` path); `Engine_pid_recorded_for_reaping` (Review Focus 5)
- [ ] **Step 2: Run** `--treenode-filter "/*/*/AntigravityRuntimeRouterTests/*"` → FAIL
- [ ] **Step 3: Implement** — the `SeedVersionFloor` call stays on the `agy` path only
- [ ] **Step 4: Run** → PASS, then the whole `Harness/Antigravity` folder: `--treenode-filter "/*/Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity*/*/*"`
- [ ] **Step 5: Commit** `Offer Antigravity on Macs that have only the desktop app`

### Task 8: Live check in the lab

**Files:**
- Create: `test/Capacitor.Cli.Daemon.Tests.Unit/Harness/Antigravity/Engine/AntigravityEngineLiveCertTests.cs` (skipped unless `KCAP_LIVE_ANTIGRAVITY_ENGINE=1`, mirroring `AntigravityReviewerLiveCertTests`)

- [ ] **Step 1:** Live tests: hosted turn writes a file in the worktree; reviewer turn runs an allowlisted MCP tool and gets a command denied; terminate leaves no engine or command process (`pgrep` on the agent-id marker)
- [ ] **Step 2: Run** on this Mac with the app signed in → PASS
- [ ] **Step 3:** `~/dev/kcap-lab/lab build --app <this worktree>` → push to `kcap-mac` (Antigravity app installed, no `agy` on PATH); Tony signs in to Antigravity there — note: his Rippling/Google account cannot sign in inside kcap-mac (no passkey), so use an account that can, or run Step 2's live tests as the end-to-end proof and record that limit
- [ ] **Step 4:** `kcap daemon` advertises `antigravity`; `kcap agent start antigravity` runs and its session is stored
- [ ] **Step 5: Commit** `Add an opt-in live check for the Antigravity app engine`
