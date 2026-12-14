# Daemon Recording and Terminal Steering Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

> **Execution:** subagent-driven, by the owner's choice. The owner lifted the hold on 2026-11-06, and agreed to the two columns in Task 17. On 2026-11-25 they set deleting the FIFO matcher as the aim, once stamps and links cover everything it handles, and ruled that the server doesn't compare a stamped row's text with its dispatch's.

**Goal:** Move transcript recording into the daemon, give remote messages an exact author, and let a person steer their own running terminal Claude session without moving it.

**Architecture:** The watcher's logic moves into a shared `Capacitor.Cli.Recording` assembly that `kcap watch` and the daemon both run. The daemon stamps rows it can place from a persisted input log. Terminal sessions are steered by a Claude Code mod that talks to the daemon and reports which row each message became.

**Tech Stack:** .NET 10 NativeAOT, SignalR, TUnit, event-sourced server (Eventuous), Claude Code mod API (TypeScript).

**Spec:** `docs/superpowers/specs/2026-11-05-daemon-recording-and-terminal-steering-design.md`. Read it before any task. Its "Agreed decisions" and failure tables are requirements.

## Global Constraints

- Two repositories: `kcap-cli` (this one) and `kcap-server`. The server pins the CLI as the `src/cli` submodule.
- Wire changes land on the server first, as optional trailing fields. An older CLI or daemon must keep today's path.
- `FrameType` values are append-only, and each new frame has a live handler before its capability joins `LocalControlCapabilities.Current`.
- Transcript event ids don't change. `TranscriptIds` is a persistence contract.
- No new Postgres tables. Claims, the input log and the steering switch are daemon files, stamps are event metadata, attribution stays in `hosted_agent_input_attribution`, and dispatch states are events on `HostedAgentInput-{agentId}`. The schema changes are nullable columns: three on `hosted_agent_pending_dispatches`, two in Task 17 and `delivery_reason` in Task 21c, so a rejected attached message keeps its reason across a projector restart; and on `hosted_agent_input_attribution`, what the spec's unknown sender and each attribution's cause need.
- Read agent-owned files with `FileShare.ReadWrite`.
- A redaction timeout holds its source, and never drops or marks the line.
- A 401 spools, and only a rejected payload drops. Status classification goes through `HookSpool.IsRetryable`.
- The PTY read loop never awaits a consumer.
- The daemon never stops a process in its own group.
- Run `dotnet publish src/Capacitor.Cli/Capacitor.Cli.csproj -c Release 2>&1 | grep -E 'IL[23][01][0-9]{2}'` before each PR. Any output fails it.
- New projects have no `InternalsVisibleTo` to a production assembly. Tests get a grant.
- One test project per production project, mirroring its directories. Throwaway paths use Helpers' `TempDir`.
- Comments follow `CLAUDE.md`: scarce, no ticket ids, no history.
- Commit subjects are one imperative clause of at most 80 characters. AI-4410 has no GitHub twin, so add a reference only when one exists, and ask rather than invent one.
- Any change to CLI surface updates `README.md` in the same PR.

## Review Focus

1. **A transcript shrinks or is rewritten under the recorder.** A vendor compacts or rotates its file. The recorder must notice the file is shorter than its byte offset and recover through the server's position. Task 1.
2. **A laptop sleeps.** The daemon's heartbeat goes stale, a hook starts a watcher, and the daemon wakes. The daemon must see it lost the claim and stop sending that source. Task 8.
3. **Two profiles on one machine.** A hook on profile B with only profile A's daemon running must spawn a watcher, and A's daemon must never take the session. Task 15.
4. **A hook fires during launch.** A hosted agent's first hook can run before anything else has happened. The claim must exist before the agent process starts. Task 9.
5. **One session in two processes.** `--resume` in a second terminal while the first is alive means two mods attach for one session id. The second is refused and the first keeps the attachment. Task 18.
6. **A forged stamp.** A client stamps a row with another session's dispatch, an attached agent's, or one its named agent's stream doesn't hold. The server ignores the stamp, the row takes today's path, and the dispatch stays where it was. Task 11

---

## How to read the tasks

Each task lists its tests, signatures and commit subject. The cycle is the same every time: write the tests, run them and see them fail, implement, run them and see them pass, then commit. Test cases use TUnit (`await Assert.That(actual).IsEqualTo(expected)`). In kcap-cli run one class with:

```bash
dotnet run --project test/<Project>/<Project>.csproj -- --treenode-filter "/*/*/<ClassName>/*"
```

In kcap-server use the same form against the test project each task names. Each milestone is one PR per repository unless a task says otherwise.

## Shared names

These are fixed here so every task uses the same ones.

```csharp
// Capacitor.Cli.Recording
public sealed record RecordingSource(string SessionId, string? AgentId, string TranscriptPath, string Vendor, string? Cwd) {
    public string Key => AgentId is null ? SessionId : $"{SessionId}-{AgentId}";
}
public interface IRecorderTransport {
    bool IsConnected { get; }
    Task<int> ConnectAsync(RecordingSource source, CancellationToken ct);       // WatcherConnect
    Task<int> SendBatchAsync(TranscriptBatch batch, CancellationToken ct);      // Cursor: SendTranscriptBatchAcked, which returns the next line. The rest: SendTranscriptBatch2
    Task SendTitleAsync(string sessionId, string title, CancellationToken ct);  // SendTitle
    Task UpdateTitleAsync(string sessionId, string title, string? model, long inputTokens, long outputTokens, long cacheReadTokens, long cacheWriteTokens, CancellationToken ct); // UpdateTitle
    Task DrainCompleteAsync(RecordingSource source, CancellationToken ct);      // WatcherDrainComplete
    event Func<string, string, Task> StopRequested;                             // key, reason
    event Func<Task> Reconnected;                                               // each recorder re-registers and rewinds
}
public sealed record RecorderContext(CapacitorServer Server, IRecorderHousekeeping Housekeeping, TimeProvider RedactionClock, Action<string> Log, Action Beat);
public interface IRowStamper {
    LineStamp? StampFor(int lineNumber, string rawLine);
    void Acknowledged(int throughLine);
}

// The client's answer for one line. It reaches the server only as the stamp on a canonical user message event
// (Task 11), never on a raw TranscriptBatch
public sealed record LineStamp(int LineNumber, Guid? DispatchId, string? AgentId, bool IsLocal);

// Capacitor.Cli.Core
public enum RecorderClaimState { None, DaemonFresh, DaemonStale }
```

---

## Milestone 1: the watcher stops re-reading (AI-3706)

`TranscriptLineIndex` (#1449) already gives every vendor a byte position: a poll seeks to its line cursor and reads a bounded tail, `WaitForFinalLineCompletionAsync` reads only the final line, and `SpoolUndeliveredTranscriptTailAsync` takes the index. A live watcher on a 15 MB transcript idles at 0.1 to 0.2% CPU, where the issue measured 5 to 7% at that size. This milestone keeps that design and closes what's left: a shrink, and tests that pin the costs.

### Task 1: Keep the line cursor when a transcript shrinks

**Files:**
- Modify: `src/Capacitor.Cli/Commands/WatchCommand.cs` (`DrainNewLines`)
- Test: create `test/Capacitor.Cli.Tests.Unit/Commands/TranscriptShrinkDrainTests.cs`; modify `test/Capacitor.Cli.Tests.Unit/Commands/IndexedTranscriptReadTests.cs`

**Interfaces:**
- Produces: a read never lowers `state.LinesProcessed`. Only a reconnect rewind does. `TranscriptLineIndex` stays the tail position for every vendor but Cursor, and `CursorByteOffset` stays Cursor's.

- [ ] **Tests:**
  - `A_file_shorter_than_the_cursor_keeps_the_cursor`: cursor at 10, file truncated to 4 lines. A drain sends nothing and `LinesProcessed` stays 10.
  - `Lines_past_the_cursor_after_a_shrink_keep_their_own_numbers`: the same file then grows to 13 lines, and the next batch holds exactly line numbers 10, 11 and 12, the server's next line onward.
  - `A_shrink_is_logged_once`: three drains on the shrunk file log one line.
  - `Reconnect_rewind_resends_exactly_the_gap`: the server is 3 lines behind, and exactly those 3 lines go out with the same line numbers as before.
  - `A_line_cut_inside_a_multibyte_character_is_held_until_complete`, with an index, in `IndexedTranscriptReadTests`.
- [ ] **Implement:** every path that sets `LinesProcessed` from a read takes the larger of the cursor and the read's position. A shrink logs once, and the flag clears when the file reaches the cursor again. Cursor keeps its quarantine. Lines written below the cursor after a shrink stay out of the live stream, because the server would drop them. Nothing sends them later: `kcap import` resumes from the server's cursor too, and `kcap import --repair-capture` restores only an ended Claude or Codex session's missing file-tool records.
- [ ] **Verify:** both classes pass, plus `ReadNewCompleteLinesAsyncTests`, `CursorReconnectRewindTests`, `HeldLineDrainTests`, `ShortLiveSessionTests` and `WatchCommandTests`.
- [ ] **Commit:** `Keep a watcher's line cursor when its transcript shrinks`

### Task 2: Pin the tail costs and measure them

**Files:**
- Modify: `src/Capacitor.Cli/Commands/WatchCommand.cs` (`ReadFinalLineSharedAsync`), only to let a test count its bytes
- Test: `test/Capacitor.Cli.Tests.Unit/Commands/IndexedTranscriptReadTests.cs`

**Interfaces:**
- Consumes: `TranscriptLineIndex`, and the test class's `CountingFileStream`.
- Produces: `internal static Task<string> ReadFinalLineAsync(FileStream stream, string path)`, which `ReadFinalLineSharedAsync` calls.

- [ ] **Tests:**
  - `The_final_wait_reads_only_the_tail`: a 10 MB file, with bytes read under 64 KiB.
  - `Spooling_the_tail_reads_only_the_tail`: a `ConsumeIfComplete` read with an index on a 10 MB file, with bytes read after the first pass under 64 KiB.
  - `A_resume_reads_the_file_once`: a first read at a high cursor reads the file, and the second reads under 64 KiB.
- [ ] **Implement:** the seam only. These pin behaviour that already holds, so a failure means the plan's reading of the code is wrong: report it rather than change the read.
- [ ] **Verify:** with a throwaway harness that isn't committed, run 60 idle polls over a 100 MB transcript with an index and report CPU per poll from `Process.TotalProcessorTime`. The number goes in the PR.
- [ ] **Commit:** `Pin the watcher's tail read costs`

---

## Milestone 2: steering proof (throwaway, gate G1)

### Task 3: Prove the mod path with real processes

Nothing here merges. Build it outside the repository, in a scratch directory.

**Files:**
- Create (scratch): `steering-proof/plugin/` (an installed-style plugin), `steering-proof/stub-daemon.mjs` (HTTP on a Unix socket), `steering-proof/log.ndjson`

- [ ] **Build:** a Node stub standing in for daemon and server, with `/attach`, `/next`, `/link` and `/undelivered`, and a mod with the spike's `session.append` link logic, submitting from `$.clock.every`. Install it with `/plugin install` from a local marketplace, not the dev-mods folder.
- [ ] **Run, and record each outcome in the log:**

| Case | What to record |
|---|---|
| Round trip | Row uuid in the link equals the uuid on the transcript line |
| Esc during a turn with a prompt queued | Row, drop, or silence |
| Exit with a prompt queued | Row, drop, or silence |
| Compaction with a prompt queued | Row, and whether it's duplicated |
| `/clear` with a prompt queued | Whether it lands in the new session, and whether the mod's state survives |
| Resume with a prompt queued | The same |
| Stub killed between push and handover | Nothing submitted |
| Row arriving after the mod reported undelivered | The late link |
| Module reload with a dispatch outstanding | Whether it's remembered |
| `socketPath` on Windows, in the VM | Works or not |
| A second process on one session | What the mod sees |

- [ ] **Decide G1 from the spec's criteria:**
  - **Pass:** every dispatch ends in the state the tables give, a Rejected dispatch never produces a row, no dispatch produces two rows, and Unconfirmed is rare. No row from an old session can be linked to a dispatch sent after `/clear` or resume.
  - **Fail:** Unconfirmed is routine. Stop Milestone 6 and bring it back to the owner.
- [ ] **Record:** add the results to the spec's "What the spike proved", including where the mod keeps its outstanding dispatch and whether `/clear` always discards the queue. If it does, take the spec's relaxed path for that case in Tasks 17 and 20. Commit the spec change alone: `Record the steering proof's results`.

---

## Milestone 3: extract the recorder (no behaviour change)

### Task 4: Create the recording assembly

**Files:**
- Create: `src/Capacitor.Cli.Recording/Capacitor.Cli.Recording.csproj`, `test/Capacitor.Cli.Recording.Tests.Unit/`
- Move: `src/Capacitor.Cli/Capture/*` to `src/Capacitor.Cli.Recording/Capture/`, and `src/Capacitor.Cli/Commands/TranscriptBatchBuffer.cs`, `src/Capacitor.Cli/SecretRedactor.cs` and `src/Capacitor.Cli/SecretPatterns.cs` to `src/Capacitor.Cli.Recording/`, with their tests. `Capture` and the redactor depend on each other, so they move together
- Move: the shared part of `test/Capacitor.Cli.Tests.Unit/WatcherPatternWarmup.cs` to `test/Capacitor.Tests.Helpers/`, because both test assemblies redact and each needs its own `[Before(Assembly)]` hook
- Modify: `src/Capacitor.Cli/Capacitor.Cli.csproj`, `Capacitor.slnx`

**Interfaces:**
- Produces: project `Capacitor.Cli.Recording`, referencing `Capacitor.Cli.Core` and `Capacitor.Models.Transcripts`, referenced by `kcap` and later `kcap-daemon`. It references neither executable.

- [ ] **Tests:** moved tests pass unchanged apart from namespaces.
- [ ] **Implement:** move files, fix namespaces, and make needed members public rather than granting `InternalsVisibleTo`.
- [ ] **Verify:** `dotnet build Capacitor.slnx`, the moved suite, and the AOT publish check.
- [ ] **Commit:** `Move transcript capture into a recording assembly`

### Task 5: Extract the per-source recorder

**Files:**
- Create: `src/Capacitor.Cli.Recording/TranscriptRecorder.cs`, `RecordingSource.cs`, `RecorderContext.cs`, `IRecorderTransport.cs`, `IRecorderHousekeeping.cs`, `IRowStamper.cs`, `NoStamps.cs`
- Create: `src/Capacitor.Cli/Commands/HubRecorderTransport.cs`
- Modify: `src/Capacitor.Cli/Commands/WatchCommand.cs`
- Move: `CursorRewriteGuard`, and the pure line helpers `TitleGenerator.IsCodexInjectedUserPrelude`, `TitleGenerator.ExtractCodexBlockText`, `GeminiImportSource.IsImportRelevantLine` and `CopilotFinalizeDrainCommand.IsShutdownLine`, so the line extractors move whole and `IRecorderHousekeeping` starts small
- Move: the tests that exercise the moved logic

**Interfaces:**
- Consumes: Task 4.
- Produces: `TranscriptRecorder(RecordingSource source, IRecorderTransport transport, IRowStamper stamper, TimeProvider time, RecorderContext context)` with `Task RunAsync(CancellationToken ct)` and `Task FinishAsync(CancellationToken ct)`. Every recorder has a full context: there is no reduced mode without one, and a test builds one from a `TempDir`. `IRecorderHousekeeping` holds what stays in `kcap` for now, with housekeeping behind four coarse calls, `PrepareAsync`, `BeforeDrainAsync`, `AfterDrainAsync` and `AfterFinalDrainAsync`, and Task 6 shrinks it. `kcap watch` becomes argument parsing, process concerns and one recorder. `LineStamp` joins `src/Capacitor.Cli.Core/Models.cs` here because `IRowStamper` names it, and Task 11 carries it onto the canonical event.

- [ ] **Tests:** the existing `WatchCommandTests`, `LiveWatchHardeningAcceptanceTests` and `CursorTailingWatcherTests` pass against the new shape. Add `A_recorder_runs_against_a_fake_transport`, asserting batches, line numbers and the drain-complete call.
- [ ] **Implement:** move the loop. `WatchState` is already in `Capacitor.Cli.Core` and stays there. Vendor code stays reachable through an interface for now, so this task can land without Task 6. Process concerns stay in `WatchCommand`: parent-pid watch, pid file, signals, heartbeat.
- [ ] **Verify:** the unit and integration suites.
- [ ] **Commit:** `Extract the transcript recorder from kcap watch`

### Task 6: Move vendor recording code down

**Files:**
- Move: from `src/Capacitor.Cli/Harness/<Vendor>/` to `src/Capacitor.Cli.Recording/Harness/<Vendor>/`, only what the recorder calls: correlators, ledgers, subagent discovery, title stores. Move `src/Capacitor.Cli/PrDetection/` and `src/Capacitor.Cli/Harness/Titles/`.
- Modify: registration sites per assembly

**Interfaces:**
- Consumes: Task 5's seam.
- Produces: `RecorderHousekeeping : IRecorderHousekeeping` in the recording assembly, holding repository and pull request detection, harness titles and subagent scans, so a daemon can use the same code. What only a host can do goes through one interface, `IRecorderHost`, in the recording assembly, with `WatchRecorderHost` in `src/Capacitor.Cli/Commands/` as `kcap`'s implementation: arming its process watches on connect, stopping the run synchronously, handing a title off, starting and stopping a child source and finishing a Grok child, opening a SQLite-backed title store, reading Antigravity usage, and the two commit coverage probes. A host that can't do one returns null or false. `WatchCommand` stops implementing `IRecorderHousekeeping`, and its per-run `null!` fields go.
- SQLite stays out of this assembly: `AntigravityGenMetadataDb`, `AntigravitySummaryTitle` and `CursorComposerTitle` stay in `kcap`, because the AOT daemon references this assembly and the SQLite native bundle must never reach it. `GitHook`, `AgentSessions`, `GrokSubagentTeardown` and `ImportHarnessTitle` stay in `kcap` too.

- [ ] **Tests:** moved tests pass. Add `The_recording_assembly_does_not_reference_kcap` as an assembly-reference assertion.
- [ ] **Implement:** one vendor per commit. Import sources and hook teardown stay in `Capacitor.Cli` unless the recorder calls them. Namespaces follow directories. Behaviour doesn't change: `KcapWatchHubTests` keeps passing.
- [ ] **Verify:** the suites and the AOT publish check.
- [ ] **Commit, per vendor:** `Move <Vendor> recording code into the recording assembly`

### Task 7: Run many sources in one process

**Files:**
- Create: `src/Capacitor.Cli.Recording/RecorderHost.cs`
- Test: `test/Capacitor.Cli.Recording.Tests.Unit/RecorderHostTests.cs`

**Interfaces:**
- Consumes: `TranscriptRecorder`.
- Produces: `RecorderHost(IRecorderTransport transport, Func<RecordingSource, IRowStamper> stampers, Func<RecordingSource, RecorderContext> contexts, TimeProvider time)` with `bool TryAdd(RecordingSource source)`, `Task FinishAsync(string key, CancellationToken ct)`, `IReadOnlyCollection<string> ActiveKeys`.

- [ ] **Tests:**
  - `A_redaction_hold_stalls_only_its_own_source`: one source held, the other's lines still arrive.
  - `A_throwing_source_does_not_stop_the_others`.
  - `Finishing_a_source_leaves_the_others_running`: finish the child key, and the parent stays in `ActiveKeys`.
  - `Adding_a_key_twice_is_refused`.
  - `Fifty_idle_sources_read_a_bounded_amount_on_a_tick`: under 8 KiB per source per tick, and above a lower bound, because the index's tail compare is what catches a rewrite, so an idle tick isn't zero. It includes a root source past its threshold.
  - `A_failed_source_is_recorded_again_after_a_backoff`: it stays in `ActiveKeys` and `TryAdd` stays refused meanwhile.
  - `A_source_that_ends_cleanly_is_not_retried`.
  - `Finishing_a_source_that_never_connected_still_drains_it`.
  - `Finishing_during_a_backoff_drains_once`.
  - `A_source_that_cannot_connect_at_finish_is_marked_for_import`.
  - `A_connect_that_never_returns_at_finish_is_marked_for_import`.
  - `Backoff_doubles_to_its_cap_and_resets_after_a_long_run`: delays of 1, 2, 4, 8, 16, 30, 30.
  - `Cancelling_a_finish_ends_the_wait_and_not_the_drain`.
- [ ] **Implement:** one loop per source, with failures isolated per source and no shared mutable state beyond the transport. A watcher has no retry, because an exception kills it and the next hook respawns it. No hook does that for a source the daemon holds, so the host retries: it keeps the entry, builds a fresh recorder, context and stamper for each attempt, and waits 1 second doubling to 30 seconds on `TimeProvider`, resetting once an attempt has connected and run past the cap. A clean return from `RunAsync` finishes the source and never retries. The retry has no ceiling here, because the daemon finishes a hosted source when its agent exits. A source that didn't connect is finished by one fresh recorder through `TranscriptRecorder.DrainOnceAsync(CancellationToken ct)`, which prepares, connects and makes the final drain without entering the loop. `RunAsync` keeps its early exit on a stop before connecting, so `kcap watch` doesn't change. That connect is bounded to 30 seconds on `TimeProvider`, because a transport can retry forever and the mark must still be reached. If it fails or times out, the source is marked for import, never dropped silently, and nothing is cut short, because nothing has been read yet. `FinishAsync`'s `ct` bounds the caller's wait only: it never cuts a final drain short, because a drain cut short loses its tail with no spool and no mark.
- [ ] **Verify:** the class passes.
- [ ] **Commit:** `Run many transcript recorders in one process`

---

## Milestone 4: hosted recording and stamps

### Task 8: One recorder per source

**Files:**
- Create: `src/Capacitor.Cli.Core/RecorderClaims.cs`
- Modify: `src/Capacitor.Cli/WatcherManager.cs` (`EnsureWatcherRunning` :309, `KillWatcher` :77, `InlineDrainAsync` :493), `src/Capacitor.Cli.Recording/RecorderHost.cs`
- Test: `test/Capacitor.Cli.Core.Tests.Unit/RecorderClaimsTests.cs`, `test/Capacitor.Cli.Tests.Unit/WatcherManagerClaimTests.cs`

**Interfaces:**
- Produces: `RecorderClaims(string directory, TimeProvider time)` with `RecorderClaimState Read(string key)`, `bool TryTake(string key, string daemonName, bool isHosted)`, `void Beat(string key)`, `void Release(string key)`, `bool IsHosted(string key)`, and `public static readonly TimeSpan Grace = TimeSpan.FromSeconds(60)`, longer than a normal daemon restart.
- A claim is one file per key, beside the watcher pid files and never one of them. Watchers keep their pid files. No claim plus a live pid means a watcher holds the source.

- [ ] **Tests, one for each row of the spec's table:**
  - `Watcher_held_source_stops_and_drains_as_today`.
  - `A_fresh_daemon_claim_signals_nothing_and_asks_the_daemon_to_finish`: assert no signal is sent, `FinishSourceAsync` is called once, and no `/hooks/transcript` post happens.
  - `A_stale_claim_on_a_terminal_session_is_taken_and_drained`.
  - `A_stale_hosted_claim_holds_back_a_hook_from_a_hosted_agent`: no post and no claim change.
  - `A_stale_hosted_claim_is_taken_and_drained_by_a_hook_from_outside_an_agent`: a hook from outside an agent takes it, so a session never goes unrecorded because its daemon is down.
  - `An_unclaimed_source_drains_as_today`.
  - `The_claim_never_touches_the_pid_file`: assert `KillWatcher` can't reach the daemon's pid.
  - `EnsureWatcherRunning_spawns_nothing_for_a_fresh_claim`.
  - `A_recorder_that_lost_its_claim_stops_sending` (Review Focus 2): a recorder holding a claim taken by a hook stops at its next tick.
- [ ] **Implement:** claim-awareness lives inside `WatcherManager`, so no vendor call site changes. A source in `RecorderHost`'s backoff keeps beating its claim, so a hosted source stays owned. Task 15 decides this for terminal sources, where not beating would let a hook take a source the daemon can't reach. Add `IDaemonRecordingClient` with `Task<bool> FinishSourceAsync(string key, CancellationToken ct)`; until Task 15 it answers false. `TranscriptRecorder` takes an optional trailing `RecorderClaims? claims = null` and checks its claim each tick when given one.
- [ ] **Verify:** both classes, plus the Claude, Gemini, Codex, Grok, OpenCode, Pi and Copilot hook suites.
- [ ] **Commit:** `Make watcher stop and drain paths honour recorder claims`

### Task 9: The daemon records hosted Claude

Built in three reviewed parts: the server's wire additions first, then the recorder's readiness with no daemon reference, then the daemon itself, then `kcap disable` and the live check.

**Files:**
- Create: `src/Capacitor.Cli.Daemon/Services/DaemonRecorder.cs`, `src/Capacitor.Cli.Daemon/Services/ServerRecorderTransport.cs`
- Modify: `src/Capacitor.Cli.Daemon/Capacitor.Cli.Daemon.csproj`, `Services/AgentOrchestrator.cs`, `Services/ServerConnection.cs`, `Services/LocalControlCapabilities.cs`, `src/Capacitor.Cli/WatcherManager.cs`
- Server: `src/Capacitor.Api.Public/Sessions/CapacitorHub.cs` (the `StopWatcher` pushes at :366 and :462), `src/Capacitor.Api.Public/WatcherTracker.cs`
- Test: `test/Capacitor.Cli.Daemon.Tests.Unit/Services/DaemonRecorderTests.cs`; server `test/Capacitor.Api.Public.Tests`

**Interfaces:**
- Consumes: `RecorderHost`, `RecorderClaims`.
- Produces: capability `recording/1`. The server pushes `StopSource(string key, string reason)` beside `StopWatcher` at both sites, and adds a hub method `WatcherDetach(string sessionId, string? agentId)`, because a source that ends by itself on a long-lived connection would otherwise stay live until the connection drops and the stale-session sweep could never reap it. `IRecorderTransport` gains `DetachAsync(RecordingSource source, CancellationToken ct)`, which `HubRecorderTransport` leaves a no-op because its connection ends with its one source. A recording connection handles `StopSource` and ignores `StopWatcher`. `ServerRecorderTransport` holds its own `HubConnection` to `/hubs/sessions`, because `WatcherConnect` takes a connection out of the UI topics and the daemon's main connection has joined its owner's. `DaemonRecorder.StartForAgent(RecordedSource source)` and `FinishAsync(string key, CancellationToken ct)`.

- [ ] **Tests:**
  - `The_claim_exists_before_the_agent_process_starts` (Review Focus 4).
  - `A_hosted_hook_spawns_no_watcher_on_a_daemon_with_recording`.
  - `A_hosted_hook_spawns_a_watcher_on_an_older_daemon`.
  - `A_hard_killed_daemon_resumes_from_WatcherConnect`: resume from the persisted list, with no line lost and none resent past the server's position.
  - `A_restart_skips_a_session_a_live_watcher_holds`.
  - `Disable_stops_a_daemon_held_source_with_no_final_drain`: nothing is sent after `kcap disable` reports that recording stopped.
  - `A_source_added_without_its_claim_is_refused`.
  - `A_finished_source_releases_its_claim_and_a_lost_one_does_not`.
  - `A_lost_source_leaves_the_persisted_list`.
  - `Stop_with_a_key_stops_only_that_source`, on the server: two keys on one connection.
  - `An_older_watcher_still_stops`, on the server: `StopWatcher` keeps its one argument.
  - `The_daemons_main_connection_keeps_its_topics_while_recording`.
  - `A_source_that_ends_by_itself_detaches_from_the_server`, including one that lost its claim.
- [ ] **Implement:** behind a daemon config flag, off by default until Task 12 proves it. Persist the list of recorded sources in the daemon's state directory. Hosted Claude only. The daemon doesn't record on a server without `WatcherDetach`, which it learns by calling that method for a key it doesn't hold. The daemon implements `IRecorderHost`. Move `GitHook`'s probing down here, taking `isClaimed` and the hook command from the host: a hosted session is claimed by definition, and the command comes from `KcapBinaryCommand.ResolveCliSibling()`, because `Resolve()` inside the daemon names the daemon binary and would read every hosted session as uncovered. All recorders share one `GitProviderRouter`, which is one per process by design. Route the `Console.Error` writes in `CursorMarkers.Quarantine` and `TranscriptSpool.MarkNeedsImport` to the recorder's log. Decide what the recorder's idle-window environment read means in a daemon, where it reads the daemon's environment rather than the session's. A clean close from the server ends a watcher rather than reconnecting it, so `ServerRecorderTransport` must not inherit that: a daemon's reconnect is the connection's own.
- [ ] **`kcap disable`, a privacy requirement.** `kcap disable` prints "Recording stopped and server data deleted", but no recorder path reads `DisabledSessions`, and on the server `SessionDeleteHandler` stops nothing and `MayIngestAsync` checks only ownership. A daemon would keep sending, and rows would likely reappear. The disable path needs a daemon call that stops a source with no final drain, and the subagent scan in `Program.cs:691-699`, which only sees `*.pid`, has to find daemon-held children too.
- [ ] **Taking and releasing a claim:**
  - `TryTake` runs under the spawn lock with the live-watcher check inside it, or a hook and the daemon can both start recorders, with a fresh claim leaving nothing to stop the second. `WithSpawnLock`, `PidAlive` and `IsWatcherAlive` live in `kcap`, so they move down first. A lost lock and a fresh corrupt claim both answer false and are retried, not read as refused. `PurgeAuxiliaryFiles`' assumption that spawn locks are safe to unlink stops holding.
  - Take before `TryAdd`, for every source including subagents. With claims, no file reads as lost, so a source added untaken silently never records.
  - Write the key byte for byte as hooks do. Claude hooks strip dashes (`ClaudeHookCommand.cs:74,275`), and any other form reads `None`, so a watcher spawns beside the daemon. Use `WatcherPaths.FromEnvironment(config)`.
  - Release after `FinishAsync` only, never after a loss. An idle-ended source that keeps an unbeaten claim reads as stale hosted, so the next hook spawns nothing and later rows have no recorder. The on-ended callback carries `LostClaim` and `EndedIdle`.
  - Drop lost sources from the persisted list, or a restart re-takes a source a hook finished.
- [ ] **What differs in a daemon,** found while moving the code. Each needs an answer here:
  - `RunWatch` calls `ClaudeJudgeWarmup` and `HostedAgent.FromEnvironment`, so a daemon recorder doesn't get them for free.
  - `git` and `gh` inherit the daemon's environment and PATH, and a failed start reads as "no repository", silently.
  - `GitProviderRouter`'s memo has no expiry, and a failed probe stores GitLab. That costs a watcher one session and would cost a daemon its whole lifetime, so give it an expiry.
  - Child start and title hand-off spawn `Environment.ProcessPath`, which in a daemon is the daemon binary.
  - `RecorderHost` disposes its recorders, so `DaemonRecorder` can't read `EndedIdle`, `SpawnedChildKeys` or a failure, and `RetireAckCursor` is never called. The host needs an on-ended callback, fired per attempt, or a failed attempt's child keys are lost.
  - A server stop during a backoff has no subscriber. No lines are lost, because the next `WatcherConnect` redelivers it, but the server waits only 10 seconds for a drain against a backoff of up to 30, so the session end can overtake the tail, and a substantive line then reactivates an ended session (`CapacitorHub.cs:375`). A hook finishing a fresh claim has the same race. Settle the order for both.
  - A recorder that lost its claim leaves the daemon's registration on the server, so a session end can wait out `StopAndDrainAsync`'s 10 seconds with no answer.
  - `ServerRecorderTransport` raises `Reconnected` to every recorder. Raise them with one handler's failure or hang isolated from the rest, because in turn, one stuck `WatcherConnect` stalls every later source's re-registration and N sources cost N round trips.
  - A send that hangs in a final drain has nothing to end it. A daemon shutdown needs a bound on `RecorderHost`, and it must spool rather than cut a drain short.
  - `ServerRecorderTransport.ConnectAsync` must honour its token. A running connect that ignores it blocks both the finish and the import mark, because only a drain-once connect has a bound.
  - A `WatcherConnect` that completes after its attempt was abandoned leaves a registration on the server until the connection drops, which on a daemon's connection is a long time. `StopAndDrainAsync` then waits out its 10 seconds for a source nobody is recording.
  - An `IOException` in both the final read and the tail read in `TranscriptRecorder` returns normally with lines neither sent, spooled nor marked, and the host's mark isn't reached. `kcap watch` shares this. Close it before the daemon relies on `FinishAsync`, and log `MarkNeedsImport`'s false in `TranscriptRecorder` as `RecorderHost` does.
  - `RecorderHost` guards a context's `Log` and `Beat`, but `RecorderHousekeeping` takes its own log delegate, so guard that one too.
- [ ] **Verify:** the suites, then one real hosted Claude session on a VM, comparing its server transcript to today's watcher path.
- [ ] **Commit:** `Record hosted Claude sessions in the daemon`

### Task 10: Stamp proof (gate G2)

The spec opens Part 2 with this measurement. It's a throwaway branch on top of Task 9.

- [ ] **Build:** log every submission and every person-authored row with timestamps on real hosted Claude and Codex sessions.
- [ ] **Run, and record:** one row per pasted message, in order, across identical text from two senders, a mid-turn paste, delayed transcript writes, slash commands and skills, attachment trailers, an Enter answering a dialog, an empty submit, a multiline paste, repeated submit Enters, and a mid-turn paste's row kind. Then run a week of normal use and measure how many sessions would suspend.
- [ ] **Decide G2:**
  - Where order or text doesn't hold, narrow the match rule in the spec and leave those cases on the FIFO matcher.
  - If routine suspension would leave little for stamps to do, stop and bring it back to the owner.
- [ ] **Record:** update the spec. Commit it alone: `Record the stamp proof's results`.

### Task 11: Stamps on the canonical event and in attribution

A stamp travels only on the canonical route (`docs/superpowers/specs/2026-11-16-canonical-transcript-ingress-design.md`, section 6). It is a field of the user message event a row produces, and a raw `TranscriptBatch` never carries one. Format 1 already reserves the field, so nothing here needs a new format number. A server that predates this task binds the field and drops it, so its rows are unstamped rows and go to the FIFO matcher, as every row does today. Only Claude is on the canonical route, so only Claude rows can be stamped

**Files:**
- CLI: create `src/Capacitor.Cli.Core/Transcripts/CanonicalBatchStamp.cs`; modify `CanonicalBatchEvent.cs`, `CanonicalBatchAssembler.cs` and `CanonicalRoute.cs` beside it, the JSON context in `src/Capacitor.Cli.Core/Models.cs`, `src/Capacitor.Cli.Recording/RecorderCanonicalRoute.cs`, and `src/Capacitor.Cli.Recording/TranscriptRecorder.cs` (`StampLines` and the chunk send in `DrainNewLines`)
- Server: create `src/Capacitor.Server.Services/Sessions/Canonical/Ingress/CanonicalStamp.cs`; modify `CanonicalIngressEvent.cs`, `CanonicalBatchReader.cs` and `CanonicalBatchContent.cs` beside it, `Ingress` and `HandleCanonicalTranscript` in `src/Capacitor.Api.Public/Hooks/SessionActivityHookHandlers.cs`, and `src/Capacitor.Server.Services/ReadModels/HostedAgentInputProjector.cs`. `UserMessageClassifier` doesn't change
- Test: CLI `test/Capacitor.Cli.Core.Tests.Unit/Transcripts/` and `test/Capacitor.Cli.Recording.Tests.Unit/`; server `test/Capacitor.Server.Tests.Ingest/Canonical/` and `test/Capacitor.Server.Tests.Agents/HostedAgentInputProjectorTests.cs`

**Interfaces:**
- Wire: an event's `stamp` is `{"dispatch_id":"<guid>","agent_id":"<agent id>"}` or `{"local":true}`, and nothing else
- CLI: `CanonicalBatchStamp(Guid? DispatchId, string? AgentId, bool Local)` replaces the reserved `JsonElement? Stamp` on `CanonicalBatchEvent`. `CanonicalBatchAssembler.Assemble(TranscriptBatch raw, IReadOnlyDictionary<int, LineStamp>? stamps, DateTimeOffset receivedAt)`, `CanonicalRoute.Encode(raw, stamps, receivedAt)` and `RecorderCanonicalRoute.TrySendAsync(chunk, stamps, cursor, ct)` take a drain's stamps by line number
- Server: `CanonicalIngressEvent.Stamp : JsonElement?`, copied by `Ingress` and kept by `CanonicalHeldLine` with the rest of the event. `CanonicalBatchContent.DroppedStamps`, each dropped stamp's line and reason (`malformed`, `subagent`, `not_user_message`). The stored metadata keys `$dispatch_id`, the id as a string, with `$dispatch_agent`, and `$local_input`, `true`, all written only by the reader

**What the client does:**
- `StampLines` keeps what `IRowStamper.StampFor` answers, and the drain hands the stamps to the canonical send. The assembler puts a line's stamp on that line's first `UserMessageReceived`. A Claude line projects at most one
- A line sent raw carries no stamp: a vendor not on the canonical list, a server that said no, a batch refused as unsupported and resent raw, the raw stretch while a route is rebuilt after a failed send, and a spooled tail, which the spool keeps as raw lines and projects only when it drains. Those rows go to the FIFO matcher. Stamps never go into the spool
- A stamp whose line produced no user message event has nowhere to go: capture replaced the line with a capture-loss line, or the projection rejected it. The recorder drops the stamp and logs the line number. The stamper has already retired the entry, so the next row is still compared with the right one, and the dispatch stays pending until the FIFO matcher or the session-end flush settles it
- A line delivered again is asked about again, since `StampFor` runs on every delivery, and the stamper answers it from its match record (Task 12). A batch the route rebuilds from its cache after a failed send keeps the stamps it was built with

**What the server checks.** This is the validation rule, and it sits in two places:
- The reader has no state. It drops a stamp that isn't an object, holds a field other than `dispatch_id`, `agent_id` and `local`, holds none of them, holds a `dispatch_id` without an `agent_id`, an `agent_id` without a `dispatch_id`, or either of them with `local`, holds a `dispatch_id` that isn't a GUID or is the empty one, an `agent_id` that isn't 1 to 128 ASCII letters, digits, `-` or `_`, since it names a stream, or a `local` that isn't `true`, sits on an event other than `UserMessageReceived`, or sits in a subagent batch, whose stream the projector never reads. It keeps the event, takes the batch and reports the drop, and `HandleCanonicalTranscript` logs a warning with the session, line and reason. It doesn't refuse the batch, as it does for anything else it doesn't understand: that would send the source raw and unstamped until it reconnects. A stamp it takes becomes `$dispatch_id` or `$local_input`, which the reader writes. Nothing else writes those keys: the reader builds metadata only from named fields and the vendor allow-list, which holds no key for Claude and never these two, and the raw normalizers copy no line field into metadata
- The projector reads the dispatch from the last page of `HostedAgentInput-{$dispatch_agent}`, 500 events, not from its pending queue. The server appends every dispatch and wake-up there before sending it, so the stream holds it before the daemon can paste it; only the launch prompt, appended at SessionStart, can be missing. It honours the dispatch only when the event names the row's session and its transport isn't the mod. A stream without the dispatch, another session's dispatch, and an attached agent's (a link credits those) leave the row on today's path, exactly as if it were unstamped. A wake-up's credits its sender and settles its expectation in the same transaction, as the text match does; any other credits its sender and leaves the pending list. Ingest admits only the session's owner, so a stamp can tie a row only to a message someone sent to that session's agent. The projector doesn't compare the row's text with the dispatch's, and doesn't check whether another row already took the dispatch: the server trusts the owner's daemon to pair them, since comparing texts is what keeps breaking
- A `$local_input` row is credited to the session's owner, as the owner fallback credits a row, and consumes no dispatch, burst or wake-up
- Replay: a row sent again has the same event id and isn't stored twice. A row already credited takes nothing more, on every path, and whatever its credit names leaves the pending lists; every path writes the credit before removing what it took. A stamped row's credit depends only on the row and the stream, so a projector rebuilt from scratch reaches the same answer, unless more than a page of the stream follows the dispatch by then

**For G2:** for each stamp it honours, the projector logs whether the FIFO matcher would have chosen the same dispatch, another one, or none, so Task 12's week of comparison needs no second build. Nothing acts on the log

- [ ] **Tests, CLI:**
  - `A_stamp_goes_on_its_lines_user_message`
  - `A_stamp_on_a_line_with_no_user_message_is_dropped`: a capture-loss line, and an assistant line
  - `A_stamped_batch_keeps_format_1`, with the stamp's one field and nothing else in its JSON
  - `A_route_rebuilt_from_its_cache_keeps_its_stamps`
  - `Stamps_reach_the_canonical_batch_from_the_recorder`, with a fake stamper and a transport that takes canonical batches
  - `A_raw_send_carries_no_stamp`: the server says no, and a 422 fallback resends the same lines raw. The stamper was still asked about each line
- [ ] **Tests, server:**
  - `A_stamped_row_takes_its_dispatch_without_matching_text`, with redacted text that would fail FIFO
  - `An_unstamped_row_still_goes_to_the_matcher`
  - `A_local_row_goes_to_the_owner_and_consumes_no_pending_dispatch`: identical text, remote dispatch pending, local row first, then the stamped row links to its dispatch only
  - `A_replayed_stamped_row_does_not_attribute_twice`, and `A_second_row_stamped_with_a_credited_dispatch_is_credited_too`
  - `A_rebuilt_projector_credits_a_stamped_row_from_the_stream_alone`: the dispatch is in its stream, but nothing is pending and no live agent is known
  - `A_stamp_naming_a_dispatch_its_agents_stream_lacks_is_ignored`: sent to another agent of the session, or named with an agent that has no stream
  - `A_stamped_wake_up_credits_its_sender_and_settles_it`, as a unique match
  - `A_stamp_whose_stream_cannot_be_read_is_ignored`
  - `A_replayed_unstamped_row_consumes_no_other_dispatch`, and the same for a burst and a wake-up
  - `A_stamp_naming_another_sessions_dispatch_is_ignored`, and that dispatch stays pending there
  - `A_stamp_naming_an_attached_agents_dispatch_is_ignored`
  - `A_stamp_on_an_event_that_is_not_a_user_message_is_dropped`
  - `A_malformed_stamp_is_dropped`: an unknown field, both fields, neither, the empty GUID, `local` false, not an object. Each batch reads as the same batch unstamped, and reports the drop
  - `A_stamp_in_a_subagent_batch_is_dropped`
  - `A_batch_with_a_malformed_stamp_is_taken_and_its_row_stored_unstamped`, through the route
  - `The_reader_writes_the_stamp_metadata_itself`, and a client can't send `$dispatch_id` or `$local_input` as vendor metadata
  - `A_held_canonical_line_keeps_its_stamp`: a line whose write failed is retried, after a restart too, and its row still takes its dispatch
  - `A_batch_without_stamps_reads_unchanged`
- [ ] **Implement:** server first, as the wire rule says, then the CLI. The projector checks the stamp before the link and FIFO checks, and a `$local_input` row skips FIFO entirely
- [ ] **Verify:** those projects and `CanonicalIngressTests`, then raise the `src/cli` submodule in a follow-up once the CLI change lands
- [ ] **Commit:** server `[AI-4410] Attribute stamped canonical rows without matching text`, CLI `Carry dispatch stamps on canonical user messages`

### Task 12: Input log and matching

The daemon side stays as the spec's Part 2 designs it, with one change: what tells a person's row from the rest is the library's projection, not a reader of its own. `Capacitor.Models.Transcripts` is where a vendor's format is read, and it already projects the line to the user message event the batch carries

**Files:**
- Create: `src/Capacitor.Cli.Daemon/Services/InputLog.cs`, `InputLogStamper.cs` and `InputAuthor.cs`, with the log file's records beside them
- Create: `src/Capacitor.Models.Transcripts/UserMessages/PersonRows.cs`
- Modify: `Services/PtyHostedAgentRuntime.cs` (`Enqueue` and `PasteAndSubmitAsync`, `DeliverLaunchPromptAsync`, `StartCompaction`, `SendRawInputAsync`, `SendSpecialKeyAsync`), `Services/PtyHostedAgentRuntimeFactory.cs`, `Services/IHostedAgentRuntime.cs`, `Services/AgentOrchestrator.cs` (`DeliverInputAsync`, and the launch that starts a recording), `Services/AgentOrchestrator.LocalIpc.cs` (`AnswerSendTextCoreAsync`), `Services/DaemonRecorder.cs` (a stamper per source), `src/Capacitor.App/ViewModels/TerminalChatInput.cs` (`SendAsync`)
- Test: `test/Capacitor.Cli.Daemon.Tests.Unit/Services/InputLogTests.cs`, `InputLogStamperTests.cs` and the PTY runtime's tests; `test/Capacitor.Models.Transcripts.Tests.Unit/UserMessages/PersonRowsTests.cs`; `test/Capacitor.App.Tests.Unit`

**Interfaces:**
- `PersonRows(ITranscriptProjection projection, string sessionId, string vendor)` with `string? Text(string line, int lineNumber)`: the line projected with a fresh context, and the text of its first `UserMessageReceived` when `UserMessageClassifier` classes it as a person's. Null for every other line. A slash command's text is the command as typed, from what the projection stores for it, so it compares with what was pasted. `static bool IsPersonText(string text, string vendor)` classes a message's own text as a person-authored row carrying it would be classed
- `InputLog(string path, TimeProvider time)` with `long AppendPending(InputAuthor author, string text)`, `void MarkWritten(long position)`, `void Abandon(long position)`, `void Suspend(string reason)`, `bool IsSuspended`, `LineStamp? Match(int lineNumber, string rawLine, string? personText)`, `void Acknowledge(int throughLine)`, `void ResetForNewProcess(int firstLine)`
- `InputAuthor`: a dispatch id with the agent it was sent to, the owner at a local surface, or the daemon's own text, whose row consumes its entry and takes no stamp
- `InputLogStamper(InputLog log, PersonRows rows) : IRowStamper`. `DaemonRecorder` gives one to a hosted Claude agent's root source and `NoStamps` to everything else
- `IHostedAgentRuntime.SendOwnerInputAsync(string text)`, which defaults to `SendUserInputAsync`: a message the owner sent from a local surface
- Text is stored as a SHA-256 hash of the text with trailing newlines trimmed. A match record holds a hash of the raw line

**Where entries come from.** The PTY runtime makes them, because it alone knows when bytes reach the PTY and in what order. It appends Pending under the lock that orders its writes, writes the paste, and marks the entry Written once the submit Enter is out. A paste that never started is abandoned. One that failed after the paste suspends stamping, because nobody can say whether a row will come
- A server dispatch makes an entry with its dispatch id. A local `SendText` or `SendTextWithAttachments` makes one for the owner, stamped local. A launch prompt makes one with its dispatch id (Task 13), or the daemon's own text from a server that sends none. Compaction's `/compact` makes one with the compaction request's dispatch id. A resume nudge and a dispatch with no id make the daemon's own text
- An entry is made only for text `PersonRows.IsPersonText` calls a person's, so a message whose row will never be compared doesn't wait at the head of the log
- A raw chunk holding a CR or LF, terminal replies aside, and a special key whose bytes hold one, suspend stamping, unless the dialog detector sees a dialog and no text has been typed since it appeared (`TerminalInput.CarriesText`). A dialog back within half a second of going is the same one, and keeps what was typed into it. The runtime's own repeated submit Enters belong to their entry and suspend nothing
- A slash command a hosted Claude agent can't paste safely is refused before it reaches the runtime, so it makes no entry: `ClaudeComposerCommands` in `Harness/Claude/`, fed by `ClaudeCommandProbe`, decides from Claude's command list as the spec's Part 2 Decision says. The orchestrator installs it before it publishes the agent, on the server launch, resume and local spawn paths, and reports the list to the server only once the server holds the agent. A remote message with no text and no files is refused there too
- The text hashed is the text pasted, the attachment trailer included

**Matching.** For each line it is asked about, the stamper:
- returns the match record's stamp when one exists for that line number and the line's hash matches, and consumes nothing. A record whose hash doesn't match suspends
- returns nothing for a line before the current process's first line, or while stamping is suspended
- runs `PersonRows.Text` on the raw line. Raw rather than redacted, because the entry's hash is of what was pasted, while the batch carries the redacted line's events. A line that isn't a person-authored row returns nothing and changes nothing
- compares the row's text with the oldest open entry, Pending or Written, because the row can be read before the write's completion is recorded. A match persists a match record (line number, line hash, and the stamp, or none for the daemon's own text) and retires the entry in one write. A mismatch, or a person-authored row with no entry, suspends

G2 found order holding and text not, so both sides compare in the server's receipt form (`ReceiptText.Of`) rather than as pasted. What the rule decides still sits in `PersonRows.Text` and `InputLog.Match`, and the rows it leaves out go unstamped to the FIFO matcher

**Suspension, crash and replay** stay as the spec says. Only a new process ends suspension. `ResetForNewProcess` discards open entries and stamps from the first line the old process didn't write, counted from the transcript as the new process starts. A Pending entry at load suspends. A match record goes once its line is acknowledged, spooled and final-drain lines included

- [ ] **Tests:**
  - `Identical_texts_from_two_senders_are_told_apart_by_position`
  - `A_row_with_no_matching_entry_goes_unstamped_and_suspends`
  - `A_raw_chunk_with_a_newline_suspends`, and `A_special_key_Enter_suspends`
  - `A_raw_chunk_without_a_newline_does_not_suspend`
  - `A_raw_Enter_never_makes_an_entry`
  - `Idle_and_end_of_file_do_not_resume_stamping`
  - `A_new_process_resumes_stamping_from_the_first_line_after_it`
  - `Suspension_survives_a_daemon_restart`
  - `A_Pending_entry_at_recovery_suspends`
  - `A_replayed_row_takes_its_stamp_from_the_match_record_and_consumes_no_entry`: identical A and B, crash after matching U to A and before the ack, and U must carry A on replay
  - `A_match_record_goes_only_after_the_line_is_acknowledged`, including spooled lines and the final drain
  - `A_mismatched_match_record_suspends`
  - `The_log_holds_no_message_text`: scan the file for the plaintext
  - `A_local_message_marks_its_row_local`
  - `A_row_read_before_its_write_is_marked_still_matches`
  - `A_redacted_line_still_stamps_by_its_raw_hash`
  - `A_failed_paste_suspends_and_an_unstarted_one_is_abandoned`
  - `A_text_no_person_row_would_carry_makes_no_entry`
  - `Person_rows_come_from_the_projection`, in `PersonRowsTests`: a human prompt, a queued prompt and a slash command give their text; a tool result, a meta row, a task notification, a compact summary and an assistant row give none
  - `TerminalChatInput_sends_plain_text_through_SendText`, in the app tests
  - `A_paste_Claude_rewrites_still_takes_its_entry`, in `InputLogTests`, with `ReceiptTextTests` pinning the receipt form
  - `An_Enter_that_can_only_answer_a_dialog_does_not_suspend`, `Text_typed_into_a_dialog_ends_the_exemption_until_the_next_dialog_appears`, and `Text_typed_into_a_dialog_still_ends_the_exemption_after_the_dialog_is_redrawn`
  - `ClaudeComposerCommandsTests`, and `A_terminal_only_command_is_refused_with_its_sentence_and_a_pasted_one_lands` on both lanes
  - `AgentOrchestratorClaudeCommandGateTests`: the gate is in place while the server registration is still held, and the list reaches the server only after it
- [ ] **Implement:** the log is one file per session in the daemon's owner-only state directory, rewritten whole through `AtomicFile` before the PTY write. Honour whatever G2 narrowed. The daemon writes a log only for a session it records, so nothing changes while `DaemonConfig.RecordHostedClaude` is off, which is its default
- [ ] **Verify:** the suites. Then, the owner's to run: turn `RecordHostedClaude` on for hosted Claude on one VM and compare stamped attribution with FIFO on the same sessions for a week, from Task 11's log
- [ ] **Commit:** `Stamp hosted rows from a persisted input log`, then `Send composer text through SendText from the terminal tab`

### Task 13: Launch prompts carry their dispatch

**Files:**
- Server: `src/Capacitor.Api.Public.Abstractions/Agents/Commands/LaunchAgentCommand.cs`; `src/Capacitor.Api.Public/Sessions/AgentStoreDataService.cs`, which builds each `LaunchAgentCommand` beside its `RegisterLaunchPrompt` (`src/Capacitor.Server.Services/Agents/HostedAgentInputQueue.cs:164`), the staged-attachment path through `src/Capacitor.Server.Services/Agents/LaunchAttachmentStaging.cs` included; `src/Capacitor.Api.Public/Agents/DaemonCommandExtensions.cs` (`LaunchAgentCommand.From`)
- CLI: `LaunchAgentCommand` in `src/Capacitor.Cli.Core/Models.cs:1718`, bound at `src/Capacitor.Cli.Daemon/Services/ServerConnection.cs:329`; the launch in `Services/AgentOrchestrator.cs`, and `Services/PtyHostedAgentRuntimeFactory.cs:172`, where `DeliverLaunchPrompt` is called
- Test: `test/Capacitor.Server.Tests.Agents`, `test/Capacitor.Api.Public.Tests`, `test/Capacitor.Cli.Daemon.Tests.Unit`

**Interfaces:**
- Produces: an optional `Guid? LaunchDispatchId` on `LaunchAgentCommand` on both sides. The record is bound by name, so a daemon that predates it ignores it

- [ ] **Tests:** `A_launch_prompt_row_is_stamped_with_its_minted_dispatch`, `A_launch_from_an_older_server_stamps_nothing`, `The_launch_command_names_the_dispatch_the_queue_registers`, and `An_older_daemon_ignores_the_launch_dispatch`
- [ ] **Implement:** mint the id once where the command is built, and give the same id to `RegisterLaunchPrompt`, so the dispatch `FlushLaunchPromptAsync` appends carries it. The daemon passes it to the launch prompt's `AppendPending`. The paste follows the existing launch path, so a launch prompt never reaches the command line. `FlushLaunchPromptAsync` runs on SessionStart, so a launch prompt's row projected before that dispatch is appended finds nothing in the agent's stream, and Task 11's projector leaves it on today's path; Task 13a credits it once the dispatch arrives
- [ ] **Verify:** those suites
- [ ] **Commit:** server `[AI-4410] Send a launch prompt's dispatch id to the daemon`, CLI `Carry a launch prompt's dispatch id to the daemon`

### Task 13a: A launch prompt's early row is credited when its dispatch arrives (server only)

The daemon is told the session started before the hook posts session-start, so it can paste the launch prompt, and the row can be stored, before `FlushLaunchPromptAsync` appends the dispatch. The session check needs that dispatch, so the row can't be credited when it's projected.

**Files:**
- Server: `src/Capacitor.Server.Core/Events/HostedAgentLaunchPromptRecorded.cs` (new), `HostedAgentInputOrigins.cs` (`Launch`); `src/Capacitor.Server.Services/Agents/HostedAgentInputQueue.cs`; `src/Capacitor.Server.Services/ReadModels/HostedAgentInputProjector.cs`, `EarlyStampedRows.cs` (new); `src/Capacitor.Server.Services/Persistence/CapacitorDb.cs`
- Test: `test/Capacitor.Server.Tests.Agents`

- [x] **Tests:** `A_launch_prompt_is_recorded_before_its_session_starts`, `A_restarted_queue_records_a_launch_prompt_from_its_record`, `A_restarted_queue_does_not_record_a_launch_prompt_twice`, `A_restarted_queue_reads_back_only_its_own_daemons_launch_prompt`, `A_discarded_launch_prompt_is_not_read_back_by_its_own_process`, `A_discarded_launch_prompt_is_not_read_back_after_a_restart`, `A_launch_prompt_discarded_by_a_restarted_server_is_not_read_back_by_the_next`, `A_launch_prompt_recorded_after_a_discard_is_read_back`, `An_agents_launch_records_land_in_the_order_they_were_registered`, `A_launch_record_that_failed_is_written_again_when_the_queue_stops`, `A_launch_discard_that_failed_is_written_again_when_the_queue_stops`, `A_failed_launch_record_is_not_written_again_after_its_prompt_was_flushed`, `A_cancelled_read_back_leaves_the_launch_to_be_read_back_on_the_next_flush`, `A_stalled_launch_write_holds_neither_the_stop_past_its_deadline_nor_the_disposal`, `A_launch_record_append_past_its_budget_counts_as_failed`, `A_launch_record_older_than_the_streams_last_page_is_not_read_back`, `A_record_written_after_its_committed_dispatch_is_not_read_back`, `A_launch_dispatch_whose_acknowledgement_was_lost_is_not_appended_again`, `A_discard_during_a_failing_launch_flush_keeps_the_prompt_dropped`, `A_discard_while_the_launch_record_is_written_keeps_the_dispatch_out`, `A_discard_while_a_launch_prompt_is_read_back_is_recorded`, `A_session_start_waits_for_a_queued_launch_record_no_longer_than_the_budget`, `A_read_back_waits_for_a_stalled_launch_write_no_longer_than_the_budget`, `A_launch_prompt_keeps_its_resolved_attachments_when_its_dispatch_append_fails`, `A_launch_row_stamped_before_its_dispatch_arrives_is_credited_to_the_launcher_once_it_does`, `Every_early_launch_row_stamped_with_the_dispatch_is_credited_to_the_launcher`, `A_restarted_projector_credits_an_early_launch_row_from_the_session_store`, `A_restarted_projector_credits_every_early_launch_row_from_the_session_store`, `A_launch_dispatch_delivered_again_credits_the_early_rows_its_first_pass_missed`, `An_early_launch_row_from_before_a_restart_is_credited_with_one_held_since`, `An_early_launch_rows_remembered_sender_is_read_again_once_its_dispatch_arrives`, `An_early_launch_row_takes_no_pending_dispatch_of_the_same_text`, `A_launch_dispatch_after_its_session_was_deleted_credits_no_row`, `Held_launch_rows_a_failed_pass_left_are_credited_when_the_dispatch_comes_again`, `An_early_launch_row_in_the_last_page_is_credited_when_the_first_page_cannot_be_read`, `A_launch_dispatch_crediting_an_early_row_publishes_the_list_its_refusal_left`, `A_launch_dispatch_delivered_again_after_a_failed_credit_publishes_the_list_its_refusal_left`, `A_stamp_whose_stream_cannot_be_read_falls_back_to_the_text_match`, `A_stamp_naming_no_recorded_dispatch_or_launch_falls_back_to_the_text_match`, `A_stamp_naming_a_discarded_launch_falls_back_to_the_text_match`, `A_stamp_naming_a_dispatch_more_than_a_page_back_is_ignored`, `An_early_launch_row_with_no_attribution_is_credited_to_the_launcher`, `A_launch_dispatch_its_row_already_took_is_not_listed_as_pending`, `A_launch_dispatch_with_no_early_row_waits_for_its_row`, `An_early_row_in_another_session_is_not_credited_by_a_launch_dispatch`
- [x] **Implement:** `RegisterLaunchPrompt` appends a `HostedAgentLaunchPromptRecorded` in the background (it runs under the daemon registry's lock) and still holds the prompt. `FlushLaunchPromptAsync` waits for that record, then appends the dispatch with `Origin = launch`, keeping resolved attachments on the prompt in case the append fails. `DiscardLaunchPrompt` appends a `HostedAgentLaunchPromptDiscarded` when it drops a held prompt, or when this process never settled the launch, as after a restart. One agent's records and discards are appended one after another, each within a 30-second budget, and `StopAsync` writes the newest again when its write failed, except a record whose prompt was already flushed; disposal after the stop doesn't wait for them again. A prompt another process recorded is read back from the newest record for its daemon in the last page of the agent's stream, once this process's own writes for that agent have landed, unless a discard came after it or a launch dispatch in that page binds it. The flush counts itself and takes the prompt under the lock the discard takes, and puts a failed prompt back under it before it stops counting, so a discard at any point in a flush, a read-back included, is recorded; the discard queues its write under that lock too, so a read-back that starts after it waits for it. A discard while the flush waits for the record keeps the dispatch out, the session start waits for the record at most 30 seconds and keeps the prompt when it isn't written, a read-back waits as long for this process's own writes, a failed flush doesn't restore a discarded prompt, a retry after a failed dispatch append first looks for the dispatch in the stream's last page, a cancelled read-back or record wait can be retried, and `StopAsync` honours its token. The projector looks a stamp up in the last page of the agent's stream only, and holds a stamped row whose dispatch that page lacks only when the page records that launch with no later record or discard for its daemon, credits it to the owner without letting it take another dispatch, wake-up or burst, and drops it when its session is deleted; any other unresolved stamp goes to the text matcher. A launch dispatch takes the held rows together with the rows stamped with it in the first and last page of the session's stream, a bound the spec states, and lets the held rows go only once all are credited, so a pass that stopped partway credits the rest when the dispatch comes again. It moves each row's credit to the sender, has `IUserMessageAttribution` forget that row's cached sender, and stays off the pending list, publishing the list each time so a refusal a failed pass retired leaves it, and with no row found it still stays off when a row already took it from the stream. No new tables, and no change to the session check
- [x] **Verify:** `test/Capacitor.Server.Tests.Agents` and `test/Capacitor.Api.Public.Tests`
- [x] **Commit:** server `[AI-4410] Credit a launch prompt's early row once its dispatch arrives`, `[AI-4410] Keep a discarded launch prompt discarded across a restart`, `[AI-4410] Credit every early row stamped with a launch dispatch`, `[AI-4410] Bound launch writes and keep a launch dispatch from landing twice`, `[AI-4410] Hold only a recorded launch's rows and keep them until credited`, `[AI-4410] Keep a sender cached before a forget from answering a later lookup`, `[AI-4410] Record a discard during any part of a launch flush and bound its wait`, `[AI-4410] Hold no rows for a discarded launch and publish every launch credit`, `[AI-4410] Bound a launch read-back's wait for this process's own writes`, `[AI-4410] Queue a launch discard's write before releasing the launch lock`, `[AI-4410] Look a stamped row's dispatch up in the last page of its stream`

### Task 14: Hosted Codex PTY (not built)

**Precondition:** Codex moves to the canonical route first (#2638). A stamp travels only on a canonical user message event, Codex still sends raw lines, and a stamp on the raw batch is ruled out, so a Codex row has nowhere to carry one. Recording hosted Codex in the daemon without stamps, if it's wanted sooner, belongs to Task 16

**Once Codex is canonical:**
- **Files:** `DaemonRecorder.cs`, its vendor gate and stamper choice. `PersonRows` needs nothing new if the Codex projection's user message events classify the way Claude's do, which the tests check
- **Tests:** `Codex_rollout_user_rows_map_to_person_text`, using the row kinds Task 10 recorded, and `A_Codex_redacted_line_still_stamps_by_its_raw_hash`
- **Implement:** add Codex PTY to the gate, with an `InputLogStamper` on its root source. App-server Codex stays as it is
- **Verify:** one real hosted Codex session on a VM
- **Commit:** `Record hosted Codex PTY sessions in the daemon`

---

## Milestone 5: terminal and other-vendor recording

### Task 15: Hooks hand terminal sessions to the daemon

**Files:**
- Modify: `src/Capacitor.Cli.Core/LocalIpc/FrameType.cs`, `LocalControlOps.cs`, `src/Capacitor.Cli.Daemon/Services/LocalControlServer.cs`, `LocalControlCapabilities.cs`, `src/Capacitor.Cli/WatcherManager.cs`
- Test: `test/Capacitor.Cli.Tests.Unit/WatcherManagerHandoffTests.cs`, `test/Capacitor.Cli.Daemon.Tests.Unit/Services/LocalControlRecordingTests.cs`

**Interfaces:**
- Produces: frames `RecordSource` and `FinishSource` and their acks, at the next free values. `IDaemonRecordingClient.TryRecordAsync(RecordingSource source, CancellationToken ct) : Task<bool>`, and a real `FinishSourceAsync`.

- [ ] **Tests:**
  - `A_hook_hands_a_terminal_session_to_its_daemon`.
  - `A_hook_on_another_profile_spawns_a_watcher` (Review Focus 3).
  - `No_daemon_spawns_a_watcher_as_today`.
  - `An_older_daemon_spawns_a_watcher`.
  - `A_daemon_restart_within_grace_spawns_no_watcher`.
  - `A_daemon_gone_past_grace_spawns_a_watcher_and_keeps_it_until_the_session_ends`.
  - `A_failed_handoff_never_blocks_the_hook_past_its_budget`.
- [ ] **Implement:** match the daemon by the hook's resolved profile and server URL. `EnsureWatcherRunning` tries the daemon first, under the per-key spawn lock. What claims left for this task:
  - Tell a daemon that's unreachable from one that refused. A terminal session whose daemon dies within `Grace` of its last hook gets no drain, so it has no recorder if the daemon never returns.
  - `RecorderHost.FinishAsync` returns silently for a key it isn't recording, so `FinishSourceAsync` must not answer true for a claimed key not yet resumed.
  - Decide the terminal beat for a backoff and for a parked first connect, which never beats. Not beating lets a hook take a source the daemon can't reach.
  - A claimed source takes the spawn lock on every hook, because the fast path needs a live watcher, so add a fresh-claim fast path.
  - A second daemon's take isn't seen by the first, and the loser's beats keep the winner's claim fresh. Pass the holder to the recorder if more than one daemon can serve a directory.
  - `FinishSourceBudget`'s 5 seconds stacks across a teardown loop: a hung daemon spends Gemini's 8-second cap, and later children lose their `subagent-stop` (`GeminiSubagentTeardown.cs:52-54`).
- [ ] **Verify:** the suites, then a real terminal session with the daemon killed and restarted mid-turn.
- [ ] **Commit:** `Hand terminal sessions to the daemon for recording`

### Task 16: Every vendor, in order

**Files:**
- Modify: the vendor gate in `DaemonRecorder.cs`, one vendor per PR
- Test: per-vendor recorder tests

- [ ] **Tests:** for each vendor, `<Vendor>_session_end_finishes_through_the_daemon`, and for vendors with subagents `<Vendor>_subagent_stop_leaves_the_parent_running`.
- [ ] **Implement:** terminal Claude first, then the others. Keep each behind the gate until a real session matches its watcher output. `RecorderHost` has no watchdog for a wedged source, and with a claim no hook reaps one, so add it before the terminal sessions, which have no agent exit to end them. Cursor and Antigravity read SQLite, which must never reach the AOT daemon, so their title stores and Antigravity's usage rows have no daemon reader. Those two stay on the fallback watcher until there's a reader the daemon can carry.
- [ ] **Before a vendor with subagents moves:** `IsWatcherAlive` reads false for a daemon-held source at `GrokHookCommand.cs:67`, `MuseHookCommand.cs:196`, `MistralVibeHookCommand.cs:83`, `CopilotFinalizeDrainCommand.cs:109` and `WatchRecorderHost.cs:33`. A source that never had a tick gets no `AfterDrainAsync` subagent scan, which matters for Codex, Gemini and OpenCode. A host can't decline by returning false yet. The Gemini, Mistral Vibe, OpenCode, Codex and Grok scans ignore `StartChildAsync`'s result, so false still logs "spawned" and, except for Grok, marks the file seen. False from `FinishGrokChildAsync` means retry, every tick, forever. Copilot: a null parent pid sets `CopilotHostMissing`, which changes idle end, and a daemon has no parent pid to pass. Muse: `MuseHookCommand` decides by pid-file liveness, which a daemon recorder doesn't have, and `KCAP_WATCHER_DIR` must match the hook's.
- [ ] **Verify:** one real session per vendor on the MacVisor VM.
- [ ] **Commit, per vendor:** `Record <Vendor> terminal sessions in the daemon`

---

## Milestone 6: steering (needs G1)

### Task 17: Server dispatch states

**Files:**
- Modify: `src/Capacitor.Server.Services/Agents/HostedAgentInputQueue.cs`, `HostedAgentInputDispatcher.cs`, `DaemonConnectionLifecycle.cs`, `src/Capacitor.Api.Public/Sessions/CapacitorHub.cs`, `src/Capacitor.Server.Services/ReadModels/HostedAgentInputProjector.cs`, `src/Capacitor.Server.Services/Sessions/PendingDispatchFlusher.cs`, `src/Capacitor.Server.Services/Persistence/CapacitorSchema.cs`, `CapacitorDb.cs`
- Create: events `HostedAgentInputHandedOver`, `HostedAgentInputLinked`, `HostedAgentInputUnconfirmed`
- Test: `test/Capacitor.Server.Tests.Agents/AttachedInputStatesTests.cs`

**Interfaces:**
- Produces, as hub methods: `Task<bool> ConfirmInputHandover(Guid dispatchId, string agentId)`, `Task ReportInputLink(Guid dispatchId, string agentId, string sessionId, Guid rowUuid)`, `Task ReportInputUnconfirmed(Guid dispatchId, string agentId, string reason)`. Rejection uses the existing `SendInputRejected`.
- Applies only to agents with `RuntimeTransport == "mod"`, from a constant this task adds and Task 18 registers with. Hosted agents are untouched.
- Rejection reasons, as constants beside the transport value: `"stopped"` and `"command"`. Task 21 turns them into copy.

- [ ] **Tests, one for each row of the spec's transitions table:**
  - `A_handover_is_confirmed_for_a_held_dispatch`.
  - `A_handover_is_refused_for_a_rejected_dispatch`.
  - `A_dropped_connection_rejects_held_dispatches`, and it needs no daemon report.
  - `A_dropped_connection_leaves_dispatches_with_the_mod`.
  - `A_link_delivers_a_dispatch`.
  - `A_drop_rejects_a_dispatch_with_the_mod`.
  - `Nothing_else_rejects_a_dispatch_with_the_mod`.
  - `A_daemon_away_past_grace_moves_with_the_mod_to_unconfirmed`.
  - `A_late_link_moves_unconfirmed_to_delivered`.
  - `No_handover_is_confirmed_while_one_is_outstanding`.
  - `An_unconfirmed_dispatch_rejects_new_messages_with_that_reason`.
  - `A_link_before_the_row_and_a_row_before_the_link_both_attribute`.
  - `A_link_after_a_daemon_restart_is_accepted`.
  - `The_matcher_skips_a_dispatch_held_for_the_mod`: identical typed text arrives first and takes the owner fallback, and the dispatch stays pending.
  - `A_flush_at_session_end_skips_with_the_mod_and_unconfirmed`: no undelivered message is appended for a dispatch that might still land.
  - `An_unconfirmed_row_is_cleared_when_the_process_exits`, and the dispatch stays Unconfirmed on its stream.
  - `A_link_is_found_by_dispatch_id_alone`: the link names a session the dispatch was never sent to, and arrives before the replacement agent attaches.
  - `A_row_in_a_later_session_attributes_in_both_orders`.
  - `A_message_starting_with_a_slash_is_refused_before_reservation`: leading spaces and newlines count, and a hosted agent still takes it.
  - `A_stopped_rejection_keeps_its_reason`.
- [ ] **Implement:** add no table. The stream is the source of truth: `ConfirmInputHandover` and the barrier decide by reading `HostedAgentInput-{agentId}` and appending at an expected version, so a handover can't race a rejection through projection lag. Add nullable `delivery_state` and `linked_row_uuid` to `hosted_agent_pending_dispatches`, with no rebuild. A non-null `delivery_state` keeps a row away from the FIFO matcher and from `PendingDispatchFlusher`, and hosted dispatches leave both columns null. Claude's first event id for a row is the row's uuid, so a link arriving first sets `linked_row_uuid`, and the row then writes the `dispatched` attribution and deletes the pending row. A row arriving first takes the owner fallback, and the link then updates that attribution row by `event_id` to `dispatched` with its dispatch id. The sender is the owner in both orders. Match a row to `linked_row_uuid` by uuid alone, because the row can land in a later session.
- [ ] **Verify:** the class, plus the existing `HostedAgentInputProjector` and `PendingDispatchFlusher` tests.
- [ ] **Commit:** `Track delivery states for attached agents`

### Task 18: Attached agents on the server

**Files:**
- Modify: `src/Capacitor.Api.Public.Abstractions/Agents/Daemon/AgentRegisteredArgs.cs`, `src/Capacitor.Server.Services/Agents/AgentInstanceRegistry.cs`, `HostedAgentAccessPolicy.cs:165`, `DaemonConnectionLifecycle.cs:47`, `src/Capacitor.Api.Public/Permissions/PersistedInterruptResolver.cs`
- Test: `test/Capacitor.Server.Tests.Agents/AttachedAgentTests.cs`

**Interfaces:**
- Produces: `RuntimeTransport` value `"mod"`, and trailing `string? ReplacesAgentId` and `string? ProcessKey` on `AgentRegisteredArgs`. Attached agent ids are derived from the session id, so they're stable across daemon restarts. The process key tells a second process from the same one attaching again.

- [ ] **Tests:**
  - `An_attached_agent_takes_input_from_its_owner_only`: a teammate with Full, an input right and a grant is refused.
  - `Hosted_agents_keep_their_rules`.
  - `A_reported_attached_agent_survives_a_daemon_reconnect`.
  - `An_attached_agent_is_never_reachable_for_permission_answers`.
  - `A_replacement_agent_inherits_the_barrier`.
  - `A_replacement_with_nothing_outstanding_takes_input_at_once`.
  - `A_second_process_on_one_session_is_refused` (Review Focus 5).
  - `The_same_process_attaching_again_is_accepted`: after a module reload and after a daemon restart.
  - `A_second_process_attaches_once_the_first_has_lapsed`.
- [ ] **Implement:** the expected-transport check accepts `"mod"` for a registration with no launch, which is why it sits behind the daemon's `steering/1` capability.
- [ ] **Verify:** the class.
- [ ] **Commit:** `Register attached terminal agents with owner-only input`

### Task 19: Daemon side

**Files:**
- Create: `src/Capacitor.Cli.Daemon/Harness/Claude/ModAttachedAgentRuntime.cs`, `src/Capacitor.Cli.Daemon/Services/SteeringEndpoint.cs`
- Modify: `Services/LaunchConsentStore.cs` (`PolicyDoc`), `Services/AgentOrchestrator.cs`, `RestartCoordinator.cs`, `LocalControlServer.cs`, `LocalControlCapabilities.cs`, `src/Capacitor.Cli.Core/DaemonStore.cs`
- Test: `test/Capacitor.Cli.Daemon.Tests.Unit/Services/SteeringEndpointTests.cs`, `Harness/Claude/ModAttachedAgentRuntimeTests.cs`, `Services/LaunchConsentStoreTests.cs`

**Interfaces:**
- Produces: routes on a new owner-only socket, `DaemonStore.SteeringSocketPath(name)`: `POST /attach`, which carries the process key, `POST /next`, `POST /link`, `POST /undelivered`, `POST /detach`. Capability `steering/1`, not advertised on Windows. A `steering` field on the consent document, `"on"` or `"off"`. A CLI command `kcap daemon steering-socket` that prints the socket for the current profile, or nothing when off, and `kcap daemon steering on|off`.

- [ ] **Tests:**
  - `Stop_touches_nothing_in_the_process`: no signal is sent to the attached pid.
  - `The_runtime_offers_no_terminal_keys_or_resize`.
  - `An_attached_agent_does_not_hold_up_a_restart`.
  - `Next_returns_nothing_until_the_server_confirms`.
  - `Held_dispatches_are_dropped_when_the_connection_drops`.
  - `The_socket_is_owner_only`.
  - `Attachments_survive_a_restart_and_are_reported_on_reconnect`.
  - `A_lapsed_attachment_marks_the_outstanding_dispatch_unconfirmed`.
  - `A_missing_or_corrupt_switch_reads_as_off`.
  - `A_switch_off_daemon_refuses_attach`.
  - `A_session_on_a_fallback_watcher_can_still_attach`.
  - `A_malformed_request_is_refused_without_harming_the_daemon`.
  - `Attach_passes_the_process_key_to_the_server`.
  - `Steering_is_refused_on_windows`: `kcap daemon steering on` says why, and the capability isn't advertised.
- [ ] **Implement:** a minimal HTTP/1.1 reader over `UnixDomainSocketEndPoint`, because `HttpListener` can't bind a Unix socket. Keep it AOT-clean. No token: the socket's mode is the authentication.
- [ ] **Verify:** the suites and the AOT publish check.
- [ ] **Commit:** `Add the daemon's steering endpoint and attached runtime`

### Task 20: The mod

**Files:**
- Create: `kcap/steering/.claude-plugin/plugin.json`, `kcap/steering/hooks/hooks.json`, `kcap/steering/hooks/register.ts`, `kcap/steering/hooks/register.test.ts`
- Modify: `kcap/.claude-plugin/marketplace.json`

**Interfaces:**
- Consumes: Task 19's routes, `$.process` for `kcap daemon steering-socket`, `$.http.fetch(url, { socketPath })`.
- Produces: plugin `kcap-steering`.

- [ ] **Tests (`claude plugin test`):**
  - `It_stays_inert_with_no_socket`.
  - `It_submits_one_dispatch_at_a_time_from_a_timer`.
  - `It_asks_for_a_dispatch_only_when_no_turn_is_running`, including after a reload mid-turn.
  - `It_links_a_row_only_when_its_text_matches`.
  - `A_row_with_nothing_outstanding_is_reported_unmatched`.
  - `A_drop_reports_rejected`.
  - `A_refused_submit_reports_rejected`.
  - `A_drop_after_an_aborted_turn_reports_stopped`, and input since the abort clears it.
  - `Idle_with_no_row_after_grace_reports_undelivered_and_never_resubmits`.
  - `The_outstanding_dispatch_survives_a_reload_and_a_session_change`.
  - `Entries_are_keyed_by_process_and_stale_keys_are_removed`.
  - `Session_end_on_clear_attaches_a_replacement_naming_the_old_agent`, with the new id taken from `classic.SessionStart`.
  - `A_refused_attach_retries_until_the_first_process_has_gone`.
  - `An_unreported_link_is_retried_after_the_daemon_returns`.
  - `A_remote_message_shows_a_notice_at_the_terminal`.
  - `A_failing_hook_passes_the_row_through`.
- [ ] **Implement:** every hook has a `.catch` that passes through. Nothing in this plugin can reach recording. Keep the outstanding dispatch, any unreported link and the running-turn flag in `$.store`, because a module variable dies on reload and `$.state` dies on `/clear` and resume. The process key is the pid plus its start time: `$.process.run(['sh','-c','echo $PPID'])` gives Claude's pid, since `$.env.get('CLAUDE_PID')` is unset in a module, and `ps -o lstart= -p <pid>` the start time. Track a running turn from `turn.start` and `turn.complete`, and don't parse the engine's reason text. Helpers are closures in `session.start`, because a mod can't bind or pass `$`. Grace is 10 seconds: a late link corrects a false alarm, so it only has to outlast a normal landing.
- [ ] **Verify:** `claude plugin validate kcap/steering`, `claude plugin test kcap/steering`, and `tsc -p kcap/steering`.
- [ ] **Commit:** `Add the kcap-steering mod`

### Task 21: Setup and surfaces

**Files:**
- Modify: `src/Capacitor.Cli/Commands/SetupCommand.cs`, `src/Capacitor.Cli.Core/Harness/Claude/ClaudePluginInstaller.cs`, `README.md`, help text in `src/Capacitor.Cli.Core/Resources/`
- Modify: `src/Capacitor.App` agent rail and chat states
- Server: the web and mobile surfaces that read `HostedAgentInputRejected`

**Interfaces:**
- Consumes: `kcap daemon steering on|off`, Task 17's states.

- [ ] **Tests:**
  - `Setup_offers_steering_and_leaves_it_off_by_default`.
  - `Turning_steering_on_installs_and_enables_the_plugin_once`.
  - `Turning_steering_off_leaves_the_plugin_installed`.
  - `An_attached_agent_does_not_read_as_hosted_in_the_rail`.
  - `Each_state_shows_its_copy`, with the spec's exact strings: "Waiting for the turn to end", "Delivered", "Not delivered, send again", "Delivery unknown, check the session before sending again", "Not delivered, the session was stopped at the terminal", "Not delivered, commands can only be run at the terminal".
  - `Setup_does_not_offer_steering_on_windows`.
  - `A_session_waiting_for_approval_shows_that_it_is_waiting_at_the_terminal`.
- [ ] **Implement:** the install is a settings write through `ClaudePluginWriter`, once per machine. Stop on an attached agent reads as disconnecting steering, and never as stopping the agent.
- [ ] **Verify:** the suites, then one end-to-end run on a macOS VM and one on Linux, each with kcap's own plugin and hooks loaded, which the proof didn't have: start `claude` in a terminal, send from the web, and watch the row land with the sender's name. If `socketPath` fails on Linux, Linux waits for its own transport as Windows does.
- [ ] **Commit:** `Offer steering in setup and show delivery states`

---

## Outside this plan

- **Remote approvals and interrupt.** The owner wants these straight after Milestone 6. They need their own short plan, once Milestone 6 has shown how the attached agent behaves.
- **Server-side message queue.** It needs its own design.
- **Retiring what's left of the FIFO matcher.** It depends on an exact signal for raw typing, which doesn't exist.

## Gates

| Gate | After | If it fails |
|---|---|---|
| G1, steering proof | Task 3 | Passed on macOS on 2026-11-06. The spec records the results. Windows and Linux `socketPath` stay open |
| G2, stamp proof | Task 10 | Not run. By the owner's choice Tasks 11 to 13 are built ahead of it, behind `RecordHostedClaude`, which stays off, so the match rule is unproven on real sessions. Where G2 shows order or text doesn't hold, the rule narrows in `PersonRows` and `InputLog.Match`. If routine suspension would leave little for stamps to do, the stamps go back to the owner |

Milestones 3 to 5 and Milestone 6 can run side by side. Milestone 6 needs nothing from Milestones 3 to 5.

Within Milestone 4, Tasks 11 to 13 run in order ahead of Task 10, and Task 14 waits for Codex on the canonical route (#2638) as well as for G2
