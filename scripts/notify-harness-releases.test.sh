#!/usr/bin/env bash
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
fail=0
check() { if [ "$2" != "$3" ]; then printf 'FAIL: %s\n got: %s\nwant: %s\n' "$1" "$2" "$3"; fail=1; fi; }

# A curl that records the body it was sent and exits as told.
mkdir "$tmp/bin"
cat >"$tmp/bin/curl" <<'C'
#!/usr/bin/env bash
cat >"$POSTED"
exit "${CURL_EXIT:-0}"
C
chmod +x "$tmp/bin/curl"
export PATH="$tmp/bin:$PATH" POSTED="$tmp/posted" CHANGELOGS="$tmp/links.json" SLACK_WEBHOOK_URL=https://slack.invalid/x
echo '{"A":{"url":"https://a"},"B":{"url":"https://b"}}' >"$CHANGELOGS"
versions() { jq -n --arg a "$1" --arg b "$2" '{version:2,data:({A:$a,B:$b}|with_entries(select(.value!="")|.value={version:.value}))}'; }
run() { rm -f "$POSTED"; bash "$here/notify-harness-releases.sh" "$tmp" >/dev/null 2>&1; }
posted() { if [ -e "$POSTED" ]; then jq -r .text "$POSTED"; fi; }
seen() { jq -r '[.data.A.version, .data.B.version] | join(" ")' "$tmp/seen.json"; }

none=':package: *No new coding agent releases since the last post*'
some=':package: *Coding agent releases*'

ago() { jq -nr --argjson days "$1" 'now - $days * 86400 | strftime("%Y-%m-%d")'; }
dates() { jq -n --arg a "$(ago "$1")" --arg b "$(ago "$2")" '{A: {released: $a}, B: {released: $b}}' >"$tmp/notes.json"; }

versions 1.0 2.0 >"$tmp/latest.json"; dates 0 12; run
check 'a first run has a line per harness' "$(posted)" "$some

*A* 1.0: released today
*B* 2.0: no change in 12 days"
check 'no link is previewed' "$(jq -c '[.unfurl_links, .unfurl_media]' "$POSTED")" '[false,false]'
check 'release dates are kept' "$(jq -r .data.B.released "$tmp/seen.json")" "$(ago 12)"
echo '{}' >"$tmp/notes.json"; run
check 'an unknown date is said to be unknown' "$(posted)" "$none

*A* 1.0: release date unknown
*B* 2.0: release date unknown"

versions 1.1 2.0 >"$tmp/latest.json"; dates 0 1
jq '.A += {shown: ["Added <b> & c", "Fixed d"], more: 3}' "$tmp/notes.json" >"$tmp/n" && mv "$tmp/n" "$tmp/notes.json"
if CURL_EXIT=22 run; then echo 'FAIL: a refused post must fail the run'; fail=1; fi
check 'a refused post keeps the old versions' "$(seen)" '1.0 2.0'
if SLACK_WEBHOOK_URL='' run; then echo 'FAIL: a missing webhook must fail the run'; fail=1; fi
check 'no webhook keeps the old versions' "$(seen)" '1.0 2.0'
run; check 'a change is posted with its notes, above the rest' "$(posted)" "$some

:new: *A* 1.0 → 1.1 (<https://a|changelog>)
• Added &lt;b&gt; &amp; c
• Fixed d
_+3 more_

*B* 2.0: no change in 1 day"

versions 1.1 '' >"$tmp/latest.json"; dates 3 1; run
check 'a failed feed is named, and nothing new is not claimed' "$(posted)" "$some

*A* 1.1: no change in 3 days
:warning: *B* could not be checked, last seen at 2.0"
check 'a failed feed keeps its version' "$(seen)" '1.1 2.0'
versions '<!channel>&1' 2.1 >"$tmp/latest.json"; run
check 'a recovered feed reports what it missed, and a version cannot carry Slack markup' "$(posted)" "$some

:new: *A* 1.1 → &lt;!channel&gt;&amp;1 (<https://a|changelog>)
_No notes found for this version_

:new: *B* 2.0 → 2.1 (<https://b|changelog>)
_No notes found for this version_"

config="$here/../.github/harness-releases"
check 'every feed has a changelog link' "$(sed -nE 's/^\["(.*)"\]$/\1/p' "$config/nvchecker.toml" | sort)" \
  "$(jq -r 'keys_unsorted[]' "$config/changelogs.json" | sort)"
[ "$fail" -eq 0 ] && echo ok || exit 1
