#!/usr/bin/env bash
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
fail=0
check() { if [ "$2" != "$3" ]; then printf 'FAIL: %s\n got: %s\nwant: %s\n' "$1" "$2" "$3"; fail=1; fi; }

cat >"$tmp/changes.md" <<'M'
# Changelog

## 1.11.0

- Not released to this feed yet

## 1.10.0

*December 8, 2026*

- chore(deps): update pins
- **Fast** [tabs](https://x.invalid/a) ([#12](https://x.invalid/12))
- Second by @someone in https://x.invalid/pull/3
- #99 Raw pull request title @someone
* @someone made their first contribution in https://x.invalid/pull/3

## 1.9.1

- Patch note
- Four
- Five

## 1.9.0

- Already posted
M
touch -t 202601021200 "$tmp/build-1.10.0"
export CHANGELOGS="$tmp/links.json"
jq -n --arg tmp "file://$tmp" '{A: {markdown: ($tmp + "/changes.md"), dated: ($tmp + "/build-{version}")},
  Same: {markdown: ($tmp + "/changes.md"), dated: ($tmp + "/none")}, New: {dated: ($tmp + "/build-{version}")},
  Broken: {markdown: ($tmp + "/none"), dated: ($tmp + "/none")}, Undated: {}, Gone: {}}' >"$CHANGELOGS"
echo '{"data":{"A":{"version":"1.9.0","released":"2025-12-01"},"Same":{"version":"1.9.0","released":"2025-12-01"},
  "Broken":{"version":"1.0"},"Undated":{"version":"1.0"},"Gone":{"version":"1.0"}}}' >"$tmp/seen.json"
echo '{"data":{"A":{"version":"1.10.0"},"Same":{"version":"1.9.0"},"New":{"version":"1.10.0"},
  "Broken":{"version":"1.1"},"Undated":{"version":"1.1"}}}' >"$tmp/latest.json"
today="$(date -u +%F)"
python3 "$here/harness-release-notes.py" "$tmp" 2>/dev/null
notes() { jq -c "$1" "$tmp/notes.json"; }

check 'every release since the last post contributes, routine notes last' "$(notes .A)" \
  '{"released":"2026-01-02","shown":["Patch note","Fast tabs","Four","Second","Five"],"more":1}'
check 'an unchanged version keeps its date' "$(notes .Same)" '{"released":"2025-12-01"}'
check 'a harness not seen before has a date and no notes' "$(notes .New)" '{"released":"2026-01-02"}'
check 'unreadable sources fail nothing and leave the date to the next run' "$(notes .Broken)" '{"released":null}'
check 'a vendor without dates counts from the day its version appeared' "$(notes .Undated.released)" "\"$today\""
check 'a failed feed is left out' "$(notes .Gone)" null
# Answers each request with the next status and prints whether it carried the token.
requests() {
  GITHUB_TOKEN=secret python3 - "$here/harness-release-notes.py" "$@" <<'P'
import runpy, sys, time, urllib.error, urllib.request
statuses = [int(status) for status in sys.argv[2:]]
def urlopen(request, timeout):
    print("token" if request.has_header("Authorization") else "anonymous", end=" ")
    status = statuses.pop(0)
    if status != 200:
        raise urllib.error.HTTPError(request.full_url, status, "", {}, None)
urllib.request.urlopen, time.sleep = urlopen, lambda seconds: None
try:
    runpy.run_path(sys.argv[1])["request"]("https://api.github.com/repos/a/b/releases")
    print("read")
except urllib.error.HTTPError as error:
    print(error.code)
P
}
check 'a refused token is dropped' "$(requests 403 200)" 'token anonymous read'
check 'a dropped token costs no retry' "$(requests 403 503 503 200)" 'token anonymous anonymous anonymous read'
check 'a refusal without the token is final' "$(requests 403 403)" 'token anonymous 403'
check 'a server error is retried' "$(requests 504 504 200)" 'token token token read'
check 'a lasting server error gives up' "$(requests 504 504 504)" 'token token token 504'
check 'a missing release is not retried' "$(requests 404)" 'token 404'
[ "$fail" -eq 0 ] && echo ok || exit 1
