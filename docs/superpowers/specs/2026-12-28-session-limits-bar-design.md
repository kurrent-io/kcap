# Session limits bar

GitHub #3658.

## Why

How much of an account's limit is left should be readable at a glance. Behind the composer's Limits
button it takes a click. A strip attached to the composer crowds it, and an app-wide bar cannot say
which account it describes when several are in use.

## Design

- A one-line bar at the bottom edge of the session pane, for local and remote sessions. It keeps its
  place across Chat, Terminal, Pull Request and Pages, and follows the selected session's account.
- It shows the vendor mark, the account, a bar and percentage per limit window, and the next reset.
  "Limit hit" replaces the reset. Without a reading it says so.
- Clicking it opens the details panel. Every line there names its font size.
- In a narrow pane the reset goes first, then the account shortens. The percentages always stay.
- The composer has no Limits button.
- The bar is hidden when the account is unknown and when no message can be sent: ended sessions and
  sessions the user only watches. Subagent panes have none of their own.

## Approaches

- **Bar on the session pane (chosen):** always visible, away from the composer, one account at a time.
- **Strip under the composer:** visible, but crowds the composer and is absent from other tabs.
- **App-wide bar:** has to show several accounts at once or guess which one matters.

## Constraints

- The Pages tab hosts a native web view, which draws over the window's overlay layer. The panel uses a
  native popup there and the overlay layer elsewhere.
