# Pull request chips in the session rail

## Why

A session with several pull requests shows only "5 PRs" in the desktop rail. That hides which PRs
they are and whether they are open or merged, so a PR seen on GitHub cannot be matched to the
session that made it. The popup behind the count lists them, but without colours.

## Goals

- A row shows up to three PRs on its status line, each with its number and coloured lifecycle icon.
- Open and draft PRs come first, then the rest; the highest number comes first within each group.
- PRs that do not fit, or are beyond three, are counted in `+N`. A row never shows fewer than one
  PR and never grows an extra line for them.
- Clicking a PR opens it. Clicking `+N` opens the existing popup, which lists every PR in the same
  order with the same coloured icons.
- A PR of the viewer's own session whose listing carries no state gets its state from the pull request
  readers, which try the signed-in `gh` first and the server second (GitHub issue 3659).
- Both sidebar layouts, keyboard and screen readers included. Each PR's accessible name and tooltip
  carry its number, state and title.

## Non-goals

- Finding a session by PR number in search: needs a server change.
- Why the server has no recorded state for some PRs: a separate issue.
- Reading PRs of teammates' sessions, which the rail deliberately never does.

## Constraints

- The rail can be 330 px wide, and status plus activity icons take a varying share of the line, so
  the number of PRs shown follows the available width.
- State is carried by the icon's shape as well as its colour, using the `KcapPr*` tokens.
- A finished session in the simplified sidebar has no status line: its PRs share the title's line. There
  it shows one PR and `+N`, so the title stays readable.
- Overview reads keep the tone cache's cadence, concurrency limit, 429 hold and access window, and
  stop while the main window is hidden. Only PRs without a listed state are read, and a
  merged one is not read again. A failed or denied
  read leaves the listed PR in place with an unknown state.
- The app is not told when a PR was linked, so the number stands in for age. Across repositories
  that is approximate.

## Approaches

1. **PRs on the status line, as many as fit, rest in `+N`** (picked): no extra height.
2. A separate line for sessions with several PRs: always fits three, but makes those rows taller.
3. Expanding the row in place: shows everything, but moves the rows below. The popup already does this job.

For missing states, reading them in the app was picked over waiting for a server fix, because the
read path already exists and the colours are the point of the change.

## Left to the builder

The panel that measures how many PRs fit, chip spacing, and how the cache tracks listed sessions
that still need a read.
