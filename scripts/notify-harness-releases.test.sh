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
echo '{"A":"https://a","B":"https://b"}' >"$CHANGELOGS"
versions() { jq -n --arg a "$1" --arg b "$2" '{version:2,data:({A:$a,B:$b}|with_entries(select(.value!="")|.value={version:.value}))}'; }
run() { rm -f "$POSTED"; bash "$here/notify-harness-releases.sh" "$tmp" >/dev/null 2>&1; }
posted() { if [ -e "$POSTED" ]; then jq -r .text "$POSTED"; fi; }
seen() { jq -r '[.data.A.version, .data.B.version] | join(" ")' "$tmp/seen.json"; }

versions 1.0 2.0 >"$tmp/latest.json"; run
check 'first run lists every version' "$(posted)" ":package: *Coding agent releases*
• *A* 1.0 (now tracked) (<https://a|changes>)
• *B* 2.0 (now tracked) (<https://b|changes>)"
run; check 'an unchanged run posts nothing' "$(posted)" ''

versions 1.1 2.0 >"$tmp/latest.json"
if CURL_EXIT=22 run; then echo 'FAIL: a refused post must fail the run'; fail=1; fi
check 'a refused post keeps the old versions' "$(seen)" '1.0 2.0'
if SLACK_WEBHOOK_URL='' run; then echo 'FAIL: a missing webhook must fail the run'; fail=1; fi
check 'no webhook keeps the old versions' "$(seen)" '1.0 2.0'
run; check 'the change is posted once accepted' "$(posted)" ":package: *Coding agent releases*
• *A* 1.0 → 1.1 (<https://a|changes>)"

versions 1.1 '' >"$tmp/latest.json"; run
check 'a failed feed is named' "$(posted)" ':warning: No version found for: B'
check 'a failed feed keeps its version' "$(seen)" '1.1 2.0'
versions 1.1 2.1 >"$tmp/latest.json"; run
check 'a recovered feed reports what it missed' "$(posted)" ":package: *Coding agent releases*
• *B* 2.0 → 2.1 (<https://b|changes>)"

versions '<!channel>&1' 2.1 >"$tmp/latest.json"; run
check 'a version cannot carry Slack markup' "$(posted)" ":package: *Coding agent releases*
• *A* 1.1 → &lt;!channel&gt;&amp;1 (<https://a|changes>)"

config="$here/../.github/harness-releases"
check 'every feed has a changelog link' "$(sed -nE 's/^\["(.*)"\]$/\1/p' "$config/nvchecker.toml" | sort)" \
  "$(jq -r 'keys_unsorted[]' "$config/changelogs.json" | sort)"
[ "$fail" -eq 0 ] && echo ok || exit 1
