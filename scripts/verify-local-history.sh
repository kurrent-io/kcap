#!/usr/bin/env bash
# Runs the tests of local history that spawn kcap and kcap-daemon against the published binaries, laid out
# as they ship: no e_sqlite3 beside them, so each loads the engine it would load on a user's machine, under
# its own signature. Run from the repository root, after publish/ and the staged native exist.
# Usage: verify-local-history.sh <rid> <sqlite-native-dir>
set -euo pipefail
usage="usage: verify-local-history.sh <rid> <sqlite-native-dir>"
rid="${1:?$usage}"; native="${2:?$usage}"
exe=""; [[ "$rid" == win-* ]] && exe=".exe"

if [[ "$rid" == *musl* && ! -f /etc/alpine-release ]]; then
  echo "Skipping: musl build output cannot execute on a glibc host"
  exit 0
fi

# The binaries take native paths, which Git Bash only prints for -W.
absolute() { if [ -n "$exe" ]; then (cd "$1" && pwd -W); else (cd "$1" && pwd); fi; }

shipped="$(mktemp -d)"; trap 'rm -rf "$shipped"' EXIT
cp "publish/cli/kcap$exe" "publish/daemon/kcap-daemon$exe" "$shipped/"
for ext in so dylib; do
  if [ -f "publish/daemon/libpty_shim.$ext" ]; then cp "publish/daemon/libpty_shim.$ext" "$shipped/"; fi
done

KCAP_TEST_BINARIES="$(absolute "$shipped")" KCAP_SQLITE_NATIVE_BASE_URL="$(absolute "$native")" \
  dotnet run --project test/Capacitor.Cli.Tests.Integration -- \
  --treenode-filter "/*/*/(DaemonHistoryTests)|(WatcherHistoryKillTests)/*"
