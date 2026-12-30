# Rail Pull Request Chips Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A rail row shows up to three of its session's PRs with number and coloured state, and a PR the server lists without a state gets one from `gh`.

**Architecture:** `PullRequestToneCache` keeps the listing as the source and overlays states it read itself for PRs listed without one. The row's single PR button becomes `RailPullRequestStrip`, which shows as many chips as its room allows and a `+N` button that opens the existing popup.

**Tech Stack:** .NET 11, Avalonia, ReactiveUI, TUnit.

**Spec:** `docs/superpowers/specs/2026-12-28-rail-pull-request-chips-design.md`

**Delivery:** two PRs. Task 1 alone, from `main` on branch `fix/unknown-pr-state`, closes GitHub issue 3659. Tasks 2 to 4 go on `feat/rail-pr-chips` with the spec and this plan. PR 3635 edits the same sidebar XAML; if it merges first, rebase before Task 3.

## Global Constraints

- At most three PRs per row; at least one always shows; one plus `+N` where the PRs share the title's line.
- Order: Open and Draft first, then the rest; highest number first within each group; ties by owner, then repository.
- Colours only through `PullRequestStatusLabel` and its `KcapPr*` tokens; icons keep their shape per state.
- Only the viewer's own sessions are read, never a teammate's; nothing while the main window is hidden.
- The listed state always wins over a read one. A merged PR is not read again.
- Tests assert behaviour, never classes, brushes or layout constants. Comments follow the repository's comment rules.
- New types get one file each. No new `InternalsVisibleTo`.

## Review Focus

- A listing that re-emits for unrelated rows while a read is in flight: the read's result still lands (Task 1).
- `gh` missing and the server unable to answer: the PR stays listed as Unknown and does not vanish (Task 1).
- The rail dragged from narrow to wide and back: PRs appear and leave, `+N` stays correct (Task 3).
- A summary refresh while a chip has keyboard focus: focus stays on it, or moves to the row if that chip is gone (Task 3).
- PRs with the same number in two repositories: each opens its own PR (Task 2).

---

### Task 1: Read the state of PRs listed without one

**Files:**
- Modify: `src/Capacitor.App/Services/PullRequestToneCache.cs`
- Test: `test/Capacitor.App.Tests.Unit/Services/PullRequestToneCacheTests.cs`

**Interfaces:**
- Consumes: `IPullRequestSource.DiscoverAsync/OverviewAsync`. The app passes `PullRequestReaderRegistry`, which already prefers `gh`; no wiring changes.
- Produces: no new public API. `Summaries` and `Tones` carry the filled-in states.

- [ ] **Step 1: Write the failing tests**, using the file's `Build()`, `ListedPr`, `Row`, `ServerRow` and `source.Lifecycles`:

  - `A_listed_pr_without_a_state_is_read_for_the_viewers_own_session`: listing `[ListedPr(7, "closed"), ListedPr(9, null)]`, `Lifecycles[9] = "merged"`. Lifecycles become `Closed, Merged`; `source.OverviewNumbers` is `[9]`; `source.Lists` is 0; the title stays `PR 9`.
  - `A_teammates_listed_pr_without_a_state_is_not_read`: `OwnerIsViewer = false`, after 15 minutes `source.Overviews` is 0 and the state is `Unknown`.
  - `A_filled_in_merge_is_not_read_again` : after 15 minutes `source.Overviews` is still 1. The same test with `"open"` reads again on the session's cadence.
  - `An_unrelated_row_change_does_not_discard_a_read_in_flight`: hold the overview with `OverviewResponses`, add another row, release; the state is filled in after that one read.
  - `A_listed_state_replaces_a_filled_in_one`: filled `Open`, then the listing says `merged`: `Merged`, with no further read.
  - `A_failed_or_denied_read_leaves_the_pr_listed_as_unknown`, with cases for transient, denied and `Capability = Unsupported`: the summary still holds the PR as `Unknown`.
  - `A_hidden_row_is_not_read_for_missing_states`, built with a `shown` filter that rejects it: `source.Overviews` is 0.

  In `A_listed_row_is_marked_from_its_listing_without_a_read`, give the "mine" row a known state and drop its two Unknown assertions, which these tests replace.

- [ ] **Step 2: Run and see them fail**

  Run: `env -u KCAP_SESSION_ID dotnet run --project test/Capacitor.App.Tests.Unit/Capacitor.App.Tests.Unit.csproj -- --treenode-filter "/*/*/PullRequestToneCacheTests/*"`
  Expected: the new tests fail on `Unknown` or on zero overviews.

- [ ] **Step 3: Implement**

  - `Entry` gains `Dictionary<PullRequestSubjectDto, string> Filled`, holding lifecycle labels read here, and the `RepoSessionPullRequests` it was last marked from.
  - A listed session joins `_sessions` when `Polled` and shown accept its row and it has a valid subject whose listed state is not `open`, `draft`, `merged` or `closed`, and whose filled label is not `Merged`. `Due` re-checks that last condition, so a session with nothing left to read stops arming the timer.
  - `MarkListed` builds each item as listed state, else `Filled`, else `Unknown`, and takes the tone from the same value through `ListedTone`. It bumps the version only when that session's listing changed or the session has just become listed; bumping on every row emission would discard each read in flight.
  - `ReadAsync` for a listed session skips `ListAsync` and reads an overview per unresolved subject. A readable result sets `Filled`, a denied one removes it, a miss leaves it. A refusal still goes through `Hold`. `Clear` must not run for a listed session, because it would drop the listing's own PRs.
  - Filled states carry no title and so need no access window; the listed title stays.
  - Update the class comment, which says a listed row is never read here.

- [ ] **Step 4: Run the class again.** Expected: all pass.
- [ ] **Step 5: Commit** `Read the state of pull requests listed without one`

### Task 2: Order the PRs and decide which fit

**Files:**
- Modify: `src/Capacitor.App/ViewModels/RailPullRequestSummary.cs`, `src/Capacitor.App/ViewModels/RailSessionViewModel.cs`
- Create: `src/Capacitor.App/ViewModels/RailPullRequestFit.cs`
- Test: `test/Capacitor.App.Tests.Unit/ViewModels/RailPullRequestSummaryTests.cs`, `RailPullRequestFitTests.cs`, `RailSessionViewModelTests.cs`

**Interfaces:**
- Produces:
  - `RailPullRequestSummary(IReadOnlyList<RailPullRequestMenuItem> menuItems)`, whose `MenuItems` is in display order.
  - `RailPullRequestMenuItem.NumberLabel`, such as `#142`.
  - `static int RailPullRequestFit.Count(IReadOnlyList<double> chipWidths, double moreWidth, double spacing, double room, int total)`; `chipWidths` holds at most three.
  - On `RailSessionViewModel`: `KcapTip PullRequestTip(RailPullRequestMenuItem item)`, `string PullRequestChipName(RailPullRequestMenuItem item)`, `string AllPullRequestsName`.

- [ ] **Step 1: Write the failing tests**

```csharp
// Summary order: input (number, lifecycle) -> MenuItems numbers
// 3 Merged, 9 Merged, 5 Open, 7 Unknown, 4 Draft -> 5, 4, 9, 7, 3

[Test]
[Arguments(200, 5, 3)]  // 3 chips + more = 48*3 + 20 + 6*3 = 182
[Arguments(181, 5, 2)]
[Arguments(150, 3, 2)]  // all three need 156, so the third becomes +1
[Arguments(156, 3, 3)]  // nothing hidden, so no room is kept for +N
[Arguments(10, 5, 1)]
[Arguments(0, 1, 1)]
public async Task Count_fits_the_room(double room, int total, int expected) =>
    await Assert.That(RailPullRequestFit.Count(
        Enumerable.Repeat(48.0, Math.Min(3, total)).ToArray(), 20, 6, room, total)).IsEqualTo(expected);
```

  In `RailSessionViewModelTests`:
  - `PullRequestChipName` is `Open PR #142, Merged: <PR title>, for <session>`, without `: <PR title>` when there is none.
  - `AllPullRequestsName` is `Show all 5 pull requests for <session>`.
  - `Two_prs_with_one_number_open_their_own_repository`: `OpenPullRequestChoiceCommand` passes on the subject it was given.

- [ ] **Step 2: Run the three classes.** Expected: they do not compile yet.
- [ ] **Step 3: Implement the members above.** Remove `ShortLabel`, `PullRequestShortLabel` and any other count-label member that has no caller after Task 3.
- [ ] **Step 4: Run the three classes.** Expected: pass.
- [ ] **Step 5: Commit** `Order a session's pull requests by state and number`

### Task 3: Show the chips in the rail

**Files:**
- Create: `src/Capacitor.App/Views/RailPullRequestStrip.cs`, `src/Capacitor.App/Views/RailStatusLinePanel.cs`
- Modify: `src/Capacitor.App/Views/SessionRailView.axaml`, `SessionRailView.axaml.cs`, `src/Capacitor.App/Views/RailKeyboard.cs`
- Test: `test/Capacitor.App.Tests.Unit/Views/RailPullRequestStripSmokeTests.cs`, `RailKeyboardSmokeTests.cs`, `MainWindowSmokeTests.cs`

**Interfaces:**
- Consumes: everything Task 2 produces, and `OpenPullRequestChoiceCommand`.
- Produces:
  - `RailPullRequestStrip : Panel` with `double ClassicRoom`, `double SimplifiedRoom`, `bool Simplified`, `bool Inline` and read-only `double MinimumWidth` (first chip plus `+N`). Its children are three chip buttons and one more-button, all `railPr`; the first is named `SessionPullRequestLink`, the last `SessionMorePullRequests`.
  - `RailStatusLinePanel : Panel` with two children, lead and slot, and `double Reserved`. The lead gets its natural width, up to the panel's width less `Reserved`; the slot gets the rest.

- [ ] **Step 1: Write the failing smoke tests**

  - `Wide_and_narrow_rails_show_as_many_prs_as_fit`: five PRs, resize wide, narrow, wide. The visible chips plus N always make 5, at least one chip shows, no chip overlaps the status mark, and the wide rail shows three.
  - `A_finished_simplified_row_shows_one_pr_and_the_rest_as_a_count`.
  - `A_chip_opens_its_own_pr_and_not_the_session`: click the second chip.
  - `More_opens_every_pr_in_order`: the popup lists five; choosing one opens it.
  - `A_summary_refresh_keeps_focus_on_the_chip`, and with that chip gone, focus is on the row.
  - In `RailKeyboardSmokeTests`: Right walks row, each visible chip, then `+N`; Left walks back; Up and Down from a chip move between rows; hidden chips are skipped.
  - In `MainWindowSmokeTests`: the picker part of `Structured_rail_tips_follow_pointer_and_keyboard_and_keep_the_pr_picker` has two PRs, which now show as two chips. Give it five, open the popup from `SessionMorePullRequests`, and expect the first choice to be the open PR.

- [ ] **Step 2: Run the three classes.** Expected: the new tests fail.
- [ ] **Step 3: Implement**

  - The strip stays an overlay beside the row button, since a button cannot hold buttons. Each layout's status line becomes a `RailStatusLinePanel` whose slot replaces the border that copied the link's width; the strip binds its room to those slots' `Bounds.Width`. The slot's width must not depend on the strip's own width, or layout never settles.
  - `Simplified` is set by a `.simplified` style, because a collapsed layout keeps its last `Bounds`. `Inline` binds to `ShowsInlinePullRequest` and caps the strip at one chip.
  - The four buttons are created once and get new `DataContext`s, so a refresh keeps focus and open tooltips. Chip widths are measured when the summary or text size changes, not read from hidden buttons.
  - A chip is `PullRequestStatusLabel` with `ShowText="False"` plus `NumberLabel`; the strip sets its tip and accessible name. A classic row with one PR keeps its `PR #142` text.
  - The more-button shows `+N` and opens the flyout from `OnPullRequestClick`. Each flyout row gets the same `PullRequestStatusLabel` in front of its detail line.
  - Remove the simplified `MaxWidth="96"` on `railPr`.
  - `RailKeyboard.LinkOf` and `RowOf` go through the strip instead of assuming the link is the row's direct sibling.

- [ ] **Step 4: Run the three classes.** Expected: pass.
- [ ] **Step 5: Commit** `Show a session's pull requests in the rail`

### Task 4: Check it for real

**Files:** none planned; fixes go to the files above.

- [ ] **Step 1:** Render rows with 1, 2, 3 and 5 PRs in open, draft, merged, closed and unknown states, in both layouts and both themes, at 330 px and wider, at 100% and 150% text. Look at each image.
- [ ] **Step 2:** Run `tools/ui-audit`'s `contrast.py`, `type_scale.py` and `axaml_a11y.py`. Expected: no new findings.
- [ ] **Step 3:** Run the whole `Capacitor.App.Tests.Unit` suite, `bash scripts/check-duplication.sh` and `bash scripts/check-comment-rules.sh`. Expected: all pass.
- [ ] **Step 4:** Publish with `dotnet publish src/Capacitor.Cli/Capacitor.Cli.csproj -c Release` and check for IL warnings only if `Capacitor.Cli.Core` changed.
- [ ] **Step 5:** Commit any fixes, then offer an independent code review.
