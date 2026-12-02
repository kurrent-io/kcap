# Pending Wake-ups in the Desktop App Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Show a hosted agent's pending kcap wake-ups in the desktop app: a counting-down strip above the composer and a bell on the session's rail row.

**Architecture:** An app-wide `PendingWakeUps` store reads `GET /api/wakeups?session_id=` for each readable hosted-agent row only when something can have changed (row appears, turn ends, fire time, settle, overdue cadence, sign-in, a transcript wake-up call), and publishes a map keyed by session id. The chat tab's `WakeUpsBannerViewModel` and the rail rows read that map; shared copy lives in `WakeUpText`.

**Tech Stack:** .NET 10 NativeAOT, Avalonia + ReactiveUI, DynamicData, System.Text.Json source generation, TUnit, WireMock.Net, `Microsoft.Extensions.Time.Testing`.

**Spec:** `docs/superpowers/specs/2026-12-01-app-pending-wakeups-design.md`

## Global Constraints

- App-only change: no kcap-server, daemon, local IPC or CLI command change; no `help-*.txt` or README change.
- Only kcap's `schedule_wakeup` / `cancel_wakeup` count; Claude Code's own `ScheduleWakeup` never does.
- Only `pending` and `claimed` wake-ups are ever shown.
- Timings: `SettleDelay` = 30 s, `OverdueEvery` = 1 min, `UnconfirmedExpiry` = 1 h, strip tick = 1 s.
- Times render through `ChatTimestamp.Of(at, time).Label` (viewer's zone: `HH:mm` today, `MMM d, HH:mm` otherwise).
- Icon: Lucide `Bell` through `views:AppIcon`, `Size="12"`, `KcapMutedBrush`. No `KcapSuccess*`, `KcapWarning*` or `KcapPurple*` on any wake-up element.
- JSON through `CapacitorJsonContext` (snake_case policy); every wire name whose snake_case differs from the server's (`wakeup_id`, `wakeups`) carries `[JsonPropertyName]`. No IL2026/IL3050 on publish.
- One type per file; comments follow the root `AGENTS.md` Comments rules (scarce, no history, no plan coordinates).
- New optional parameters go second-from-last, except where the callers pass the neighbouring arguments positionally with the same type (`ServerClients`, `SessionStatusDots.ForRow`, `SessionStatusDots.Rollup`): there they go last.
- Tests: behaviour only, no brush/class/layout assertions; filter with `--treenode-filter`.

## Review Focus

1. **The app sleeps past a fire time.** On wake the countdown must never go negative and the store must read at once, not a cadence later. → Task 3 `A_fire_time_missed_while_asleep_reads_on_the_next_drain`, Task 4 `Countdown_clamps_below_zero`.
2. **The chat tab's session id changes** (a restart's successor, a feed switch). The strip must show the new session's wake-ups, never the old one's. → Task 5 `A_session_id_change_swaps_the_strip`.
3. **Prompts with leading blank lines, indentation or a single 4 KB line.** The summary is the first non-blank line, trimmed; the full prompt stays available. → Task 4 `Summary_is_the_first_non_blank_line`.
4. **Signing out or switching account.** Wake-ups read under the old credential must disappear and not come back until a new sign-in reads them. → Task 3 `A_signed_out_read_clears_everything_until_sign_in`.
5. **A row that updates often without changing state** (the directory republishes on every daemon snapshot). Only real transitions may read. → Task 3 `Unchanged_row_updates_do_not_read`.

---

### Task 1: The wake-up list client

**Files:**
- Create: `src/Capacitor.Cli.Core/WakeUps/ListedWakeUpDto.cs`, `ListWakeUpsDto.cs`, `SessionWakeUpsRead.cs`, `SessionWakeUpsReadKind.cs`, `SessionWakeUpsClient.cs`
- Modify: `src/Capacitor.Cli.Core/Models.cs` (the `CapacitorJsonContext` attribute list, near `[JsonSerializable(typeof(List<Plans.SessionPlanDto>))]`)
- Test: `test/Capacitor.Cli.Core.Tests.Unit/WakeUps/SessionWakeUpsClientTests.cs`

**Interfaces:**
- Produces (namespace `Capacitor.Cli.Core.WakeUps`):
  - `public sealed record ListedWakeUpDto { [JsonPropertyName("wakeup_id")] public Guid WakeUpId { get; init; } public string State { get; init; } = ""; public DateTimeOffset FireAt { get; init; } public DateTimeOffset ScheduledAt { get; init; } public string Prompt { get; init; } = ""; public string? Outcome { get; init; } public DateTimeOffset? SettledAt { get; init; } }`
  - `public sealed record ListWakeUpsDto { [JsonPropertyName("wakeups")] public IReadOnlyList<ListedWakeUpDto> WakeUps { get; init; } = []; }`
  - `public enum SessionWakeUpsReadKind { Ready, Refused, Unsupported, SignedOut, Unreachable }`
  - `public sealed record SessionWakeUpsRead(SessionWakeUpsReadKind Kind, IReadOnlyList<ListedWakeUpDto> WakeUps) { public static SessionWakeUpsRead Of(SessionWakeUpsReadKind kind) => new(kind, []); }`
  - `public sealed class SessionWakeUpsClient(HttpClient http, string serverUrl) { public Task<SessionWakeUpsRead> ReadAsync(string sessionId, CancellationToken ct); }`

- [ ] **Step 1: Write the failing tests**, in the `SessionPlansClientTests` style (WireMock `Serve(status, body)` on path `/api/wakeups`, plus its `ThrowingHandler` / `CancellingHandler`):

```csharp
[Test] public async Task A_listing_parses_every_field_and_sends_the_session_id() {
    // body: {"wakeups":[{"wakeup_id":"6f1c2a8e-0b1d-4c3e-9a7f-2d5e8b9c0a11","state":"pending","fire_at":"2026-12-01T13:59:00Z",
    //   "scheduled_at":"2026-12-01T13:29:00Z","prompt":"Read CI","outcome":null,"settled_at":null}]}
    await Assert.That(read.Kind).IsEqualTo(SessionWakeUpsReadKind.Ready);
    await Assert.That(read.WakeUps.Single().WakeUpId).IsEqualTo(Guid.Parse("6f1c2a8e-0b1d-4c3e-9a7f-2d5e8b9c0a11"));
    await Assert.That(read.WakeUps.Single().State).IsEqualTo("pending");
    await Assert.That(read.WakeUps.Single().FireAt).IsEqualTo(DateTimeOffset.Parse("2026-12-01T13:59:00Z"));
    await Assert.That(read.WakeUps.Single().Prompt).IsEqualTo("Read CI");
    await Assert.That(server.LogEntries.Single().RequestMessage.Query!["session_id"].Single()).IsEqualTo("s 1/x");
}
[Test] public async Task Unauthorized_reads_as_signed_out()                    // 401 → SignedOut
[Test] public async Task A_coded_refusal_reads_as_refused()                    // 403 {"error":"session_not_owned","message":"…"} → Refused
[Test] public async Task An_uncoded_404_or_405_reads_as_unsupported()          // [Arguments(404)] [Arguments(405)], body "" → Unsupported
[Test] public async Task A_server_error_or_unreadable_body_reads_as_unreachable() // 500, and 200 with "not json" → Unreachable
[Test] public async Task A_transient_failure_reads_as_unreachable()            // ThrowingHandler(new HttpRequestException()) → Unreachable
[Test] public async Task The_callers_cancellation_propagates()                 // CancellingHandler + cancelled token → throws OperationCanceledException
```

The session id in the first test (`"s 1/x"`) proves it is query-escaped, not path-built.

- [ ] **Step 2: Run** `dotnet run --project test/Capacitor.Cli.Core.Tests.Unit/Capacitor.Cli.Core.Tests.Unit.csproj -- --treenode-filter "/*/*/SessionWakeUpsClientTests/*"`. Expected: build fails, `SessionWakeUpsClient` not defined.

- [ ] **Step 3: Implement the five types and register `[JsonSerializable(typeof(ListWakeUpsDto))]`.** `ReadAsync` mirrors `SessionPlansClient.ReadAsync`: `GET {base}/api/wakeups?session_id={Uri.EscapeDataString(sessionId)}`; status mapping 401 → `SignedOut`; 2xx with a parsed body → `Ready`; 404/405 whose body has no `error` string → `Unsupported`; any other 4xx with an `error` string → `Refused`; everything else, an unparseable body and `HttpReadFailures.IsTransient` exceptions → `Unreachable`. Read the error body with `JsonDocument` and `JsonElementExtensions`, not a DTO.

- [ ] **Step 4: Run the tests again.** Expected: all pass.

- [ ] **Step 5: Commit** `git add src/Capacitor.Cli.Core/WakeUps src/Capacitor.Cli.Core/Models.cs test/Capacitor.Cli.Core.Tests.Unit/WakeUps && git commit -m "Read a session's wake-ups from the server"`

---

### Task 2: The app's wake-up source

**Files:**
- Create: `src/Capacitor.App/Services/IWakeUpSource.cs`, `src/Capacitor.App/Services/ServerWakeUpSource.cs`
- Modify: `src/Capacitor.App/Services/ServerClients.cs`
- Test: `test/Capacitor.App.Tests.Unit/Services/ServerWakeUpSourceTests.cs`, `test/Capacitor.App.Tests.Unit/Services/ServerClientsTests.cs`

**Interfaces:**
- Consumes: Task 1's `SessionWakeUpsClient`, `SessionWakeUpsRead`, `SessionWakeUpsReadKind`.
- Produces:
  - `public interface IWakeUpSource { Task<SessionWakeUpsRead> ReadAsync(string sessionId, CancellationToken ct); }`
  - `public sealed class ServerWakeUpSource : IWakeUpSource, IAsyncDisposable { public ServerWakeUpSource(ConfigRoot config, ProfileContext? profiles, ProfileOverrides env, MachineAuth machine, AuthenticatedServerReads<SessionWakeUpsClient>.ClientFactory? factory = null, LocalRoot? localRoot = null); public void InvalidateAuthentication(); }`
  - `ServerClients(…, IAsyncDisposable? senders = null, IAsyncDisposable? wakeUps = null)`: appended last, because every caller passes the other `IAsyncDisposable?` arguments positionally.

- [ ] **Step 1: Write the failing tests.** In `ServerWakeUpSourceTests`, mirror `ServerPlanSourceTests`: `A_null_profile_reads_signed_out_without_building_a_client` and `A_signed_out_read_retires_the_client_and_the_next_read_builds_a_new_one`, with `SessionWakeUpsReadKind.SignedOut`. In `ServerClientsTests`, extend the disposal-order test so a seventh spy `"wake-ups"` is disposed after `"senders"`, and add `Sign_in_invalidates_the_wake_up_source` (a `ServerWakeUpSource` built with a counting factory: a read, `NotifySignInCompleted()`, a read → the factory ran twice).

- [ ] **Step 2: Run** `dotnet run --project test/Capacitor.App.Tests.Unit/Capacitor.App.Tests.Unit.csproj -- --treenode-filter "/*/*/ServerWakeUpSourceTests/*"`. Expected: build fails.

- [ ] **Step 3: Implement** `ServerWakeUpSource` the way `ServerPlanSource` is built, with no `LastReads` cache (the store caches): `ReadAsync` calls `_reads.ReadAsync((c, t) => c.ReadAsync(sessionId, t), r => r.Kind == SessionWakeUpsReadKind.SignedOut, SessionWakeUpsRead.Of(SignedOut), SessionWakeUpsRead.Of(Unreachable), ct)`. In `ServerClients`, add `wakeUps` to the cleanup sequence after senders (`"wake-up source"`), and to `_invalidateAuthentication`.

- [ ] **Step 4: Run** the two test classes. Expected: pass.

- [ ] **Step 5: Commit** `git commit -m "Add the app's server wake-up source"` (the files above).

---

### Task 3: The pending wake-ups store

**Files:**
- Create: `src/Capacitor.App/Services/PendingWakeUps.cs`, `src/Capacitor.App/Services/PendingWakeUp.cs`, `src/Capacitor.App/Services/SessionWakeUps.cs`, `src/Capacitor.App/Services/WakeUpPhase.cs`
- Test: `test/Capacitor.App.Tests.Unit/Services/PendingWakeUpsTests.cs`, `test/Capacitor.App.Tests.Unit/Services/FakeWakeUpSource.cs`

**Interfaces:**
- Consumes: Task 2's `IWakeUpSource`; `IAgentDirectory` (`Rows`, `LocalDaemonOnAppServer`).
- Produces:
  - `public sealed record PendingWakeUp(Guid WakeUpId, DateTimeOffset FireAt, string Prompt, bool Claimed);`
  - `public enum WakeUpPhase { Upcoming, WakingUp, Overdue }`
  - `public sealed record SessionWakeUps(IReadOnlyList<PendingWakeUp> Items, DateTimeOffset ReadAt) { public PendingWakeUp Next => Items[0]; public WakeUpPhase PhaseOf(PendingWakeUp item, DateTimeOffset now); }`. Items are never empty and are ordered by `FireAt`. `PhaseOf`: `now < FireAt` → Upcoming; `!Claimed && ReadAt >= FireAt + PendingWakeUps.SettleDelay` → Overdue; otherwise → WakingUp.
  - `public sealed class PendingWakeUps : IDisposable`:
    - `public static readonly TimeSpan SettleDelay` (30 s), `OverdueEvery` (1 min), `UnconfirmedExpiry` (1 h).
    - `public PendingWakeUps(IAgentDirectory directory, IWakeUpSource source, TimeProvider time, IObservable<Unit>? signInCompleted = null)`
    - `public IObservable<IReadOnlyDictionary<string, SessionWakeUps>> Changes` (distinct by content) and `public IReadOnlyDictionary<string, SessionWakeUps> Current`, keyed by session id. A session with no open wake-up is absent; an empty map is `FrozenDictionary<string, SessionWakeUps>.Empty`.
    - `public void Refresh(string? sessionId)`: no-op for null or a session that is not readable.
    - `internal static bool Readable(AgentRow row, bool localOnAppServer)`: `SessionId` non-empty, `!IsAttached`, `!AgentRow.IsTerminalStatus(row.Status)`, and either `Origin == Local && localOnAppServer` or `Origin == Remote && OwnerIsViewer == true`.

The behaviour the tests pin:
- **Reads happen on:** a readable session first seen; a turn end (`AwaitingInput` goes from not-true to true, or `Status` from not-`Idle` to `Idle`); `Refresh`; for each open item, `FireAt` and `FireAt + SettleDelay` when the last successful read was earlier; every `OverdueEvery` after the last read while any item is at or past `FireAt + SettleDelay`; sign-in completed (all entries dropped first).
- **Results:** `Ready` → the entry becomes the `pending`/`claimed` items (`Claimed = state == "claimed"`) with `ReadAt` = the clock when the read finished. `Refused` → the entry is cleared and the next trigger reads again. `Unsupported` → every entry is cleared and nothing reads until sign-in completes. `SignedOut` → the same. `Unreachable` → the entry is kept unchanged.
- **Expiry:** an item with `ReadAt < FireAt` is dropped once `now >= FireAt + UnconfirmedExpiry`.
- **Single-flight per session:** a trigger during a read queues one follow-up, and a result from before an invalidation (sign-in, row removed) is discarded. Follow `PullRequestToneCache`'s version-per-entry, lock, single `ITimer` armed for the earliest due moment, and `Tick`/`Drain` loop.
- A row that leaves the directory, or stops being readable, drops its entry.

- [ ] **Step 1: Write `FakeWakeUpSource`** (test project): `List<string> Reads`, `Func<string, CancellationToken, Task<SessionWakeUpsRead>> Respond` defaulting to an empty `Ready`, and helpers `static SessionWakeUpsRead Listing(params (string State, DateTimeOffset FireAt, string Prompt)[] rows)`.

- [ ] **Step 2: Write the failing tests**, in `PullRequestToneCacheTests`' style (`FakeAgentDirectory`, `ArmedTimeProvider`, `WaitUntilAsync`, a local `Row(id, sessionId)` built with `AgentRow.FromLocal` and `with { … }`):

```csharp
[Test] public async Task A_readable_session_is_read_once_when_it_appears()             // Reads == ["s1"]; Current["s1"].Next.Prompt == "Read CI"
[Test] public async Task Only_pending_and_claimed_wake_ups_are_kept()                  // listing: pending, claimed, sent, cancelled → Items.Count == 2, second Claimed
[Test] public async Task A_session_with_no_open_wake_up_is_absent()                    // listing: only "confirmed" → !Current.ContainsKey("s1")
[Test] public async Task A_turn_end_reads_again()                                      // update row AwaitingInput=true → Reads.Count == 2; Status "Idle" on a remote own row → 3
[Test] public async Task Unchanged_row_updates_do_not_read()                           // 10 AddOrUpdate with the same Status/AwaitingInput → Reads.Count == 1
[Test] [Arguments("attached")] [Arguments("terminal-status")] [Arguments("remote-unowned")] [Arguments("local-off-app-server")] [Arguments("server-row")]
public async Task Unreadable_rows_are_never_read(string kind)                          // Reads is empty after the row appears and Refresh("s1")
[Test] public async Task The_fire_time_and_the_settle_delay_each_read()                // fire in 5 min: Advance(5m) → 2 reads; Advance(30s) → 3 reads
[Test] public async Task An_overdue_wake_up_is_read_every_minute_until_it_settles()    // still pending after settle: Advance(1m) ×2 → +2 reads; then listing empty → entry gone, Advance(5m) → no more reads
[Test] public async Task A_fire_time_missed_while_asleep_reads_on_the_next_drain()     // Advance(2h) in one step → a read happens without a further Advance
[Test] public async Task Unconfirmed_items_expire_an_hour_after_their_fire_time()      // source Unreachable after the first read; Advance(FireAt + 1h) → entry gone
[Test] public async Task A_refusal_clears_and_the_next_trigger_reads_again()           // Refused → absent; turn end → read
[Test] public async Task Unsupported_stops_every_read_until_sign_in()                  // Unsupported → absent; turn end, Refresh → no read; signIn.OnNext → read
[Test] public async Task A_signed_out_read_clears_everything_until_sign_in()           // two sessions shown; SignedOut on one → both absent; no reads until signIn.OnNext
[Test] public async Task Unreachable_keeps_the_last_listing()                          // Ready then Unreachable → Current["s1"] unchanged
[Test] public async Task A_trigger_during_a_read_queues_one_follow_up()                // gate the first read; Refresh ×3 → after release exactly 2 reads total
[Test] public async Task A_removed_row_drops_its_entry_and_its_timers()                // remove row → absent; Advance past fire → no read
[Test] public async Task PhaseOf_reads_upcoming_waking_and_overdue()                   // pure SessionWakeUps test over the three cases and the claimed exception
```

- [ ] **Step 3: Run** `dotnet run --project test/Capacitor.App.Tests.Unit/Capacitor.App.Tests.Unit.csproj -- --treenode-filter "/*/*/PendingWakeUpsTests/*"`. Expected: build fails.

- [ ] **Step 4: Implement the four types** to the interface and behaviour above. Subscribe to `directory.Rows.Connect().ToCollection().CombineLatest(directory.LocalDaemonOnAppServer, …)` as `PullRequestToneCache` does, and keep each session's last `(Status, AwaitingInput)` to detect turn ends. Publish only when the map's content changes; a record holding a list does not compare by value, so compare items with `SequenceEqual`.

- [ ] **Step 5: Run the tests again.** Expected: all pass. Then run the class three times in a row to catch timing flakes: `for i in 1 2 3; do dotnet run --project … -- --treenode-filter "/*/*/PendingWakeUpsTests/*" || break; done`.

- [ ] **Step 6: Commit** `git commit -m "Keep the pending wake-ups of every hosted agent"`.

---

### Task 4: The strip's view model and the shared copy

**Files:**
- Create: `src/Capacitor.App/ViewModels/WakeUpText.cs`, `src/Capacitor.App/ViewModels/WakeUpsBannerViewModel.cs`, `src/Capacitor.App/ViewModels/WakeUpRow.cs`
- Test: `test/Capacitor.App.Tests.Unit/ViewModels/WakeUpTextTests.cs`, `test/Capacitor.App.Tests.Unit/ViewModels/WakeUpsBannerViewModelTests.cs`

**Interfaces:**
- Consumes: Task 3's `SessionWakeUps`, `PendingWakeUp`, `WakeUpPhase`; `ChatTimestamp.Of`.
- Produces:
  - `public static class WakeUpText`:
    - `string Countdown(TimeSpan remaining)`: negative → `"0:00"`; under 1 h `"m:ss"`; under 24 h `"h:mm:ss"`; otherwise `"{d}d {h}h"`.
    - `string Relative(TimeSpan remaining)`: under 1 min `"in under a minute"`; under 1 h `"in {m}m"`; under 24 h `"in {h}h {m}m"`; otherwise `"in {d}d {h}h"`.
    - `string Summary(string prompt)`: the first non-blank line, trimmed.
    - `string Header(SessionWakeUps wakeUps, TimeProvider time)`
    - `string? Fact(SessionWakeUps? wakeUps, TimeProvider time)`
  - `public sealed class WakeUpRow : ReactiveObject { Guid WakeUpId; string TimeText; string Summary; string Prompt; string StateText; }`
  - `public sealed class WakeUpsBannerViewModel : ReactiveObject, IDisposable { public WakeUpsBannerViewModel(TimeProvider time); IAvaloniaReadOnlyList<WakeUpRow> Rows; int Count; bool HasRows; bool IsExpanded; ReactiveCommand<Unit, Unit> ToggleCommand; string HeaderText; string AccessibleName; event Action? Ticked; internal void Show(SessionWakeUps? wakeUps); internal void Tick(); internal bool IsTickingForTesting; }`

Exact copy, with `{t}` = `ChatTimestamp.Of(next.FireAt, time)!.Label` and `{cd}` = `Countdown(next.FireAt - now)`:

| Soonest phase | One wake-up | `n` > 1 wake-ups |
|---|---|---|
| Upcoming | `Wake-up in {cd}` | `{n} wake-ups · next in {cd}` |
| WakingUp | `Waking up…` | `{n} wake-ups · waking up…` |
| Overdue | `Overdue since {t}` | `{n} wake-ups · overdue since {t}` |

- `Fact`: Upcoming `Wake-up at {t} ({Relative})`, WakingUp `Waking up`, Overdue `Wake-up overdue since {t}`; with `n` > 1 append ` · {n} pending`; null for null.
- Row `StateText`: Upcoming `in {cd}`, WakingUp `Waking up…`, Overdue `Overdue`. Row `TimeText` = `{t}` of that row.
- `AccessibleName`: `Wake-ups, {n} pending, next at {t}, expanded|collapsed`. It names the time, not the countdown, so it never changes every second.

- [ ] **Step 1: Write the failing tests:**

```csharp
// WakeUpTextTests
[Test] [Arguments(272, "4:32")] [Arguments(5, "0:05")] [Arguments(3_900, "1:05:00")] [Arguments(97_200, "1d 3h")]
public async Task Countdown_formats_by_magnitude(int seconds, string expected)
[Test] public async Task Countdown_clamps_below_zero()                         // Countdown(-3s) == "0:00"
[Test] [Arguments(30, "in under a minute")] [Arguments(240, "in 4m")] [Arguments(7_500, "in 2h 5m")] [Arguments(273_600, "in 3d 4h")]
public async Task Relative_formats_by_magnitude(int seconds, string expected)
[Test] public async Task Summary_is_the_first_non_blank_line()                 // "\n \n  Check CI \nthen reviews" → "Check CI"
[Test] public async Task Header_and_fact_follow_the_soonest_phase()            // the table above, all six header cells and three facts, clock in UTC with LocalTimeZone = UTC
// WakeUpsBannerViewModelTests
[Test] public async Task Show_lists_rows_soonest_first_and_folds()             // 2 items → Count 2, Rows[0] soonest, IsExpanded false
[Test] public async Task Tick_counts_down_and_switches_to_waking_up()          // HeaderText "Wake-up in 0:02"; Advance(2s); Tick() → "Waking up…"
[Test] public async Task Show_null_hides_folds_and_stops_ticking()             // expanded, then Show(null) → !HasRows, !IsExpanded, !IsTickingForTesting
[Test] public async Task Ticking_runs_only_while_there_are_rows()              // IsTickingForTesting false → Show(one) true
[Test] public async Task The_accessible_name_carries_count_time_and_fold()     // "Wake-ups, 1 pending, next at 13:59, collapsed" → toggle → "…, expanded"
```

- [ ] **Step 2: Run** `… --treenode-filter "/*/*/WakeUpTextTests/*"` and `… "/*/*/WakeUpsBannerViewModelTests/*"`. Expected: build fails.

- [ ] **Step 3: Implement.** The banner owns a 1-second `ITimer` from `time.CreateTimer`, armed while `HasRows` and disarmed otherwise. Its callback schedules `Tick` on `RxSchedulers.MainThreadScheduler`. `Tick` re-reads the clock, updates `HeaderText` and each row's `StateText`, and raises `Ticked`. `Rows` sync through `StableRows.Sync`, keyed by `WakeUpId`, so a re-read does not rebuild rows. Model the fold behaviour on `BackgroundTasksViewModel`.

- [ ] **Step 4: Run both classes.** Expected: pass.

- [ ] **Step 5: Commit** `git commit -m "Add the wake-up strip's view model and copy"`.

---

### Task 5: The strip in the chat tab

**Files:**
- Create: `src/Capacitor.App/ViewModels/WakeUpActivity.cs`
- Modify: `src/Capacitor.App/ViewModels/ChatTabViewModel.cs` (both constructors; the two `_planActivity?.Apply` sites near lines 2215 and 2256; `StartFeed`/`Clear` sites near 1576 and 2038; `RefreshAgentStatus`; `Dispose` near 2538), `src/Capacitor.App/ViewModels/WorkspaceViewModel.cs`, `src/Capacitor.App/ViewModels/RemoteSessionViewModel.cs`, `src/Capacitor.App/Views/ChatTabView.axaml` (`ComposerColumn`, beside `BackgroundTasksBanner`), `src/Capacitor.App/ViewModels/SessionStatusDots.cs` (`Present` only)
- Test: `test/Capacitor.App.Tests.Unit/ViewModels/WakeUpActivityTests.cs`, `test/Capacitor.App.Tests.Unit/ViewModels/ChatTabViewModelTests.WakeUpStrip.cs`, `test/Capacitor.App.Tests.Unit/Views/ChatTabViewSmokeTests.cs`

**Interfaces:**
- Consumes: Task 3's `PendingWakeUps` (`Changes`, `Refresh`), Task 4's `WakeUpsBannerViewModel`, `WakeUpText.Fact`.
- Produces:
  - `public sealed class WakeUpActivity { public bool Apply(IEnumerable<ChatProjectionResult> lines); public void Clear(); }`: true when the batch carried a non-error result for a call whose `KcapToolCatalogue.Match(name)?.Tool` is `"schedule_wakeup"` or `"cancel_wakeup"`. It pairs calls to results by `ToolCallId` across batches, as `PlanActivity` does.
  - `ChatTabViewModel(…, PendingWakeUps? wakeUps = null, ChatMarks? chatMarks = null)` on both constructors (second-from-last), and `public WakeUpsBannerViewModel WakeUps { get; }`.
  - `WorkspaceViewModel` and `RemoteSessionViewModel` take `PendingWakeUps? wakeUps = null` beside `IPlanSource? plans` and pass it to their `ChatTabViewModel`. `SubagentPaneViewModel` passes nothing, so a subagent pane never shows the strip.
  - `SessionStatusDots.Present(…, bool turnAttested = false, string? wakeUp = null, bool stale = false)`: the fact goes immediately after the status sentence.

- [ ] **Step 1: Write the failing tests:**

```csharp
// WakeUpActivityTests
[Test] public async Task A_settled_kcap_schedule_or_cancel_reports_true()      // names: "mcp__plugin_kcap_kcap-flows__schedule_wakeup", "cancel_wakeup"
[Test] public async Task Claude_s_own_ScheduleWakeup_and_errors_report_false() // "ScheduleWakeup" result; kcap call with ToolIsError → false
[Test] public async Task A_call_and_its_result_in_separate_batches_pair_up()
// ChatTabViewModelTests.WakeUpStrip (RunOnUiAsync, [NotInParallel("AvaloniaSession")], the Claude() harness with a PendingWakeUps over FakeAgentDirectory + FakeWakeUpSource)
[Test] public async Task The_strip_shows_the_sessions_pending_wake_up()        // Chat.WakeUps.HasRows; HeaderText starts "Wake-up in "
[Test] public async Task A_transcript_schedule_result_reads_the_session_again() // append the kcap schedule_wakeup call + result lines; TickAsync → source.Reads.Count == 2
[Test] public async Task A_session_id_change_swaps_the_strip()                 // sessionId subject s1 → s2: rows show s2's prompt, never s1's
[Test] public async Task The_status_card_carries_the_wake_up_fact()            // Chat.AgentStatus.Tip contains "Wake-up at "
[Test] public async Task The_strip_clears_when_the_wake_up_settles()           // listing becomes empty after Refresh → !Chat.WakeUps.HasRows
// SessionStatusDotsTests
[Test] public async Task A_wake_up_fact_follows_the_status_sentence()          // Present("Running", true, true, …, wakeUp: "Wake-up at 13:59 (in 4m)").Facts[1].Text
// ChatTabViewSmokeTests
[Test] public async Task The_wake_up_toggle_folds_by_keyboard()                // focus the toggle, Space → expanded list visible; Space → hidden
```

- [ ] **Step 2: Run** the four classes with `--treenode-filter`. Expected: build fails.

- [ ] **Step 3: Implement.** In the chat tab:
  - Combine the admitted session id (the existing `admittedSessionId`) with `wakeUps.Changes`, filter before `ObserveOn(RxSchedulers.MainThreadScheduler)`, and feed `WakeUps.Show(map.GetValueOrDefault(id))`.
  - Call `_wakeUps?.Refresh(_sessionId)` when `WakeUpActivity.Apply` returns true at each `_planActivity?.Apply` site, and clear the activity where `_planActivity` starts a feed or clears.
  - `RefreshAgentStatus` passes `wakeUp: WakeUpText.Fact(current, _time)`. On `WakeUps.Ticked`, call `RefreshAgentStatus` only when that fact string changed.

  In the view, add a `Border x:Name="WakeUpsBanner"` that copies `BackgroundTasksBanner`'s chrome and toggle. The header is an `AppIcon Kind="Bell"` plus `HeaderText`, with `AutomationProperties.Name="{Binding AccessibleName}"`. The rows are `TimeText` and `Summary`, with `ToolTip.Tip="{Binding Prompt}"`, and `StateText` right-aligned. Shift the later `Grid.Row` indices of `ComposerColumn` and add one `RowDefinition`.

- [ ] **Step 4: Run the classes again**, then the whole `ChatTabViewModelTests` class. Expected: pass.

- [ ] **Step 5: Commit** `git commit -m "Show pending wake-ups above the composer"`.

---

### Task 6: The bell in the rail

**Files:**
- Modify: `src/Capacitor.App/ViewModels/SessionStatusDots.cs` (`ForRow`, `Rollup`), `src/Capacitor.App/ViewModels/RailSessionViewModel.cs`, `src/Capacitor.App/ViewModels/RailGroupViewModel.cs`, `src/Capacitor.App/ViewModels/SessionRailViewModel.cs`, `src/Capacitor.App/Views/SessionRailView.axaml` (after the row's `views:AgentStatusMark`)
- Test: `test/Capacitor.App.Tests.Unit/ViewModels/RailSessionViewModelTests.cs`, `test/Capacitor.App.Tests.Unit/ViewModels/SessionStatusDotsTests.cs`

**Interfaces:**
- Consumes: Task 3's `SessionWakeUps`, Task 4's `WakeUpText.Fact`, Task 5's `Present(wakeUp:)`.
- Produces:
  - `SessionStatusDots.ForRow(AgentRow row, bool pending, bool answerExpected = false, RunningWork work = default, string? wakeUp = null)` and `Rollup(…, IReadOnlyDictionary<string, RunningWork>? work = null, IReadOnlyDictionary<string, string>? wakeUps = null)`, where `wakeUps` is keyed by row `Key`. Both are appended last, because callers pass the earlier arguments positionally.
  - `RailSessionViewModel(…, IObservable<IReadOnlyDictionary<string, SessionWakeUps>>? wakeUps = null, IObservable<RailSort>? sort = null)`, with `public bool HasWakeUp` and `public string? WakeUpTip`.
  - `RailGroupViewModel(…, IObservable<IReadOnlyDictionary<string, SessionWakeUps>> wakeUps, IObservable<bool>? endedListPartial = null)` and `SessionRailViewModel(…, IObservable<IReadOnlyDictionary<string, SessionWakeUps>>? wakeUps = null, Func<string, Task<RailPreferences>>? bindUserPreferences = null)`, each second-from-last. `SessionRailViewModel` marshals the map once (`ObserveOn(RxSchedulers.MainThreadScheduler).Replay(1).RefCount()`), as it does `prs`.

- [ ] **Step 1: Write the failing tests:**

```csharp
// RailSessionViewModelTests
[Test] public async Task A_pending_wake_up_shows_the_bell_and_the_tooltip_fact()  // map {s1: fire in 4m} → HasWakeUp; WakeUpTip == "Wake-up at {t} (in 4m)"; Tooltip contains it
[Test] public async Task The_status_word_stays_idle()                             // AwaitingInput=true row with a wake-up → Status.Label == "Idle"
[Test] public async Task An_age_tick_refreshes_the_relative_time()                // Advance(1m); ageTicks.OnNext → WakeUpTip ends "(in 3m)"
[Test] public async Task No_wake_up_hides_the_bell()                              // empty map → !HasWakeUp, WakeUpTip null
// SessionStatusDotsTests
[Test] public async Task A_rollup_carries_each_rows_wake_up_fact()                // Rollup(rows, …, wakeUps: {key: "Wake-up at …"}) → the row's detail contains it
```

- [ ] **Step 2: Run** both classes. Expected: build fails.

- [ ] **Step 3: Implement.** `RailSessionViewModel`'s `_status` pipeline adds the wake-ups map, looked up by `current.SessionId`, and `ageTicks` (or `Observable.Return(Unit.Default)` when null, started once), and passes `wakeUp: WakeUpText.Fact(…, _time)` to `ForRow`. `HasWakeUp`/`WakeUpTip` come from the same lookup and tick. `RailGroupViewModel` builds the per-key fact map from the rows in its group on the same inputs, and passes it to `Rollup`; it forwards the raw map to each row. In the view, after the row's `AgentStatusMark`: `<views:AppIcon Kind="Bell" Size="12" Foreground="{StaticResource KcapMutedBrush}" Margin="0,0,6,0" VerticalAlignment="Center" IsVisible="{Binding HasWakeUp}" ToolTip.Tip="{Binding WakeUpTip}" AutomationProperties.Name="{Binding WakeUpTip}" />`.

- [ ] **Step 4: Run both classes**, then `RailKeyboardSmokeTests` and `SessionRailFirstPaintSmokeTests`. Expected: pass.

- [ ] **Step 5: Commit** `git commit -m "Mark sessions with a pending wake-up in the rail"`.

---

### Task 7: Wire it into the app and verify

**Files:**
- Modify: `src/Capacitor.App/App.axaml.cs` (plan source near line 1299; `ServerClients` near 1305; tone cache near 1373; the workspace/remote-session factories near 1515, 1532 and 1570; `SessionRailViewModel` near 2712; the teardown lists that dispose `_pullRequestTones`, near 558, 589 and 3589)

**Interfaces:**
- Consumes: everything above.

- [ ] **Step 1: Wire.**
  - `var wakeUpSource = new ServerWakeUpSource(_config, profiles, _serverEnv, _machineEnv, localRoot: _localRoot);` beside `plans`.
  - `new ServerClients(serverLane, workContext, pullRequests, plans, planArtifacts, senders, wakeUps: wakeUpSource)`.
  - `var pendingWakeUps = new PendingWakeUps(directory, wakeUpSource, _time, serverClients.SignInCompleted);` beside `pullRequestTones`, held in a `_pendingWakeUps` field and disposed wherever `_pullRequestTones` is.
  - `wakeUps: pendingWakeUps` beside each `plans: plans`.
  - `wakeUps: pendingWakeUps.Changes` on the `SessionRailViewModel`.

- [ ] **Step 2: Build the solution.** Run `dotnet build Capacitor.slnx`. Expected: 0 errors, 0 warnings (IDE0005 is enforced).

- [ ] **Step 3: Check AOT.** Run `dotnet publish src/Capacitor.Cli/Capacitor.Cli.csproj -c Release 2>&1 | grep -E 'IL[23][01][0-9]{2}'`. Expected: no output.

- [ ] **Step 4: Run the repo checks.** Run `bash scripts/check-duplication.sh` and `bash scripts/check-comment-rules.sh`. Expected: both pass.

- [ ] **Step 5: Run the suites.** Run `dotnet run --project test/Capacitor.App.Tests.Unit/Capacitor.App.Tests.Unit.csproj` and `dotnet run --project test/Capacitor.Cli.Core.Tests.Unit/Capacitor.Cli.Core.Tests.Unit.csproj`. Expected: all pass. If a test outside this change fails, rerun it alone before judging it.

- [ ] **Step 6: Check it live.** Start a hosted agent from the app and have it call `schedule_wakeup` with `delay_minutes: 2`. Expected:
  - The strip shows "Wake-up in 1:5x", counting down.
  - The rail row shows the bell, with "Wake-up at HH:mm (in 2m)" in its tooltip, and the status word stays "Idle".
  - At the fire time it reads "Waking up…", then the strip and the bell disappear when the prompt arrives.

- [ ] **Step 7: Commit** `git commit -m "Wire pending wake-ups into the desktop app"`.
