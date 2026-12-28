#!/usr/bin/env bash
# Posts every harness to Slack: first those with a new version since the last run and what changed in it, then
# one line each for the rest, with the days since their last release.
# Usage: notify-harness-releases.sh <work-dir>
# <work-dir> holds nvchecker's latest.json, harness-release-notes.py's notes.json and, after a first run,
# seen.json, which is rewritten only once Slack has accepted the post. Without SLACK_WEBHOOK_URL the message is
# only printed and the run fails.
set -euo pipefail
work="$1"
changelogs="${CHANGELOGS:-$(cd "$(dirname "$0")/.." && pwd)/.github/harness-releases/changelogs.json}"
seen="$work/seen.json"
latest="$work/latest.json"
notes="$work/notes.json"
[ -e "$seen" ] || echo '{"version":2,"data":{}}' >"$seen"
[ -e "$notes" ] || echo '{}' >"$notes"

text="$(jq -rn --slurpfile seen "$seen" --slurpfile latest "$latest" --slurpfile links "$changelogs" --slurpfile notes "$notes" '
  # Slack reads <!channel> and links out of unescaped text, and versions and notes come from outside.
  def literal: gsub("&"; "&amp;") | gsub("<"; "&lt;") | gsub(">"; "&gt;");
  def age: if . == null then "release date unknown"
    else (((now | strftime("%Y-%m-%d") | strptime("%Y-%m-%d") | mktime) - (strptime("%Y-%m-%d") | mktime)) / 86400 | floor
      | if . <= 0 then "released today" elif . == 1 then "no change in 1 day" else "no change in \(.) days" end) end;
  $links[0] as $links
  | [$links | to_entries[] | {name: .key, url: .value.url, old: $seen[0].data[.key].version,
      new: $latest[0].data[.key].version, notes: ($notes[0][.key] // {})}] as $all
  | [$all[] | select(.new != null and .old != null and .old != .new)
     | ":new: *\(.name)* \(.old | literal) → \(.new | literal) (<\(.url)|changelog>)\n"
       + (if (.notes.shown // []) == [] then "_No notes found for this version_"
          else (.notes.shown | map("• " + literal) | join("\n"))
            + (if .notes.more > 0 then "\n_+\(.notes.more) more_" else "" end) end)] as $changed
  | [$all[] | select(.new != null and (.old == null or .old == .new))
     | "*\(.name)* \(.new | literal): \(.notes.released | age)"] as $same
  | [$all[] | select(.new == null)
     | ":warning: *\(.name)* could not be checked" + (if .old then ", last seen at \(.old | literal)" else "" end)] as $failed
  | [ (if $changed == [] and all($all[]; .old != null and .new != null) then ":package: *No new coding agent releases since the last post*"
        else ":package: *Coding agent releases*" end),
      $changed[],
      ($same + $failed | if . != [] then join("\n") else empty end) ]
  | join("\n\n")')"

printf '%s\n' "$text"
if [ -z "${SLACK_WEBHOOK_URL:-}" ]; then
  echo 'SLACK_WEBHOOK_URL is not set; nothing was posted.' >&2
  exit 1
fi

jq -n --arg text "$text" '{text: $text, unfurl_links: false, unfurl_media: false}' |
  curl -fsS --max-time 30 -H 'Content-Type: application/json' --data-binary @- "$SLACK_WEBHOOK_URL" >/dev/null

# nvchecker drops a feed that failed from latest.json; keeping its last version reports what it missed on recovery.
jq -n --slurpfile seen "$seen" --slurpfile latest "$latest" --slurpfile notes "$notes" \
  '{version: 2, data: ($seen[0].data + ($latest[0].data | with_entries(.value.released = $notes[0][.key].released)))}' >"$seen.tmp"
mv "$seen.tmp" "$seen"
