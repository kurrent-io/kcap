#!/usr/bin/env bash
# Posts harness versions that changed since the last run to Slack, with any feed that returned none.
# Usage: notify-harness-releases.sh <work-dir>
# <work-dir> holds nvchecker's latest.json and, after a first run, seen.json, which is rewritten only once
# Slack has accepted the post. Without SLACK_WEBHOOK_URL the message is only printed and the run fails.
set -euo pipefail
work="$1"
changelogs="${CHANGELOGS:-$(cd "$(dirname "$0")/.." && pwd)/.github/harness-releases/changelogs.json}"
seen="$work/seen.json"
latest="$work/latest.json"
[ -e "$seen" ] || echo '{"version":2,"data":{}}' >"$seen"

text="$(jq -rn --slurpfile seen "$seen" --slurpfile latest "$latest" --slurpfile links "$changelogs" '
  # Slack reads <!channel> and links out of unescaped text, and versions come from outside.
  def literal: gsub("&"; "&amp;") | gsub("<"; "&lt;") | gsub(">"; "&gt;");
  $seen[0].data as $old | $latest[0].data as $new | $links[0] as $links
  | [$links | to_entries[] | .key as $name | $new[$name].version as $v
     | select($v != null and $v != $old[$name].version)
     | "• *\($name)* \(if $old[$name] then "\($old[$name].version | literal) → \($v | literal)" else "\($v | literal) (now tracked)" end) (<\(.value)|changes>)"] as $changed
  | [$links | keys_unsorted[] | select($new[.] == null)] as $failed
  | [ (if $changed != [] then ":package: *Coding agent releases*\n" + ($changed | join("\n")) else empty end),
      (if $failed != [] then ":warning: No version found for: " + ($failed | join(", ")) else empty end) ]
  | join("\n\n")')"

if [ -z "$text" ]; then
  echo 'No new harness releases.'
  exit 0
fi
printf '%s\n' "$text"
if [ -z "${SLACK_WEBHOOK_URL:-}" ]; then
  echo 'SLACK_WEBHOOK_URL is not set; nothing was posted.' >&2
  exit 1
fi

jq -n --arg text "$text" '{text: $text, unfurl_links: false}' |
  curl -fsS --max-time 30 -H 'Content-Type: application/json' --data-binary @- "$SLACK_WEBHOOK_URL" >/dev/null

# nvchecker drops a feed that failed from latest.json; keeping its last version reports what it missed on recovery.
jq -n --slurpfile seen "$seen" --slurpfile latest "$latest" \
  '{version: 2, data: ($seen[0].data + $latest[0].data)}' >"$seen.tmp"
mv "$seen.tmp" "$seen"
