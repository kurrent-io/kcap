#!/usr/bin/env bash
# Runs the tests of local history that spawn kcap and kcap-daemon against the binaries in a release archive.
# It ships no e_sqlite3 beside them, so each loads the engine it would load on a user's machine, under its
# own signature. Run from the repository root.
# Usage: verify-local-history.sh <rid> <archive-dir> <sqlite-native-dir>
set -euo pipefail
usage="usage: verify-local-history.sh <rid> <archive-dir> <sqlite-native-dir>"
rid="${1:?$usage}"; archives="${2:?$usage}"; native="${3:?$usage}"

if [[ "$rid" == *musl* && ! -f /etc/alpine-release ]]; then
  echo "Skipping: musl build output cannot execute on a glibc host"
  exit 0
fi

# The binaries take native paths, which Git Bash only prints for -W.
absolute() { if [[ "$rid" == win-* ]]; then (cd "$1" && pwd -W); else (cd "$1" && pwd); fi; }

shipped="$(mktemp -d)"; trap 'rm -rf "$shipped"' EXIT
if [[ "$rid" == win-* ]]; then
  7z x "$archives/kcap-$rid.zip" "-o$(absolute "$shipped")" > /dev/null
else
  tar xzf "$archives/kcap-$rid.tar.gz" -C "$shipped"
fi

# Assigned on their own lines, so a missing directory stops here: with KCAP_TEST_BINARIES empty the tests run
# the built binaries, and pass.
KCAP_TEST_BINARIES="$(absolute "$shipped/bin")"
KCAP_SQLITE_NATIVE_BASE_URL="$(absolute "$native")"
export KCAP_TEST_BINARIES KCAP_SQLITE_NATIVE_BASE_URL

dotnet run --project test/Capacitor.Cli.Tests.Integration -- \
  --treenode-filter "/*/*/(DaemonHistoryTests)|(WatcherHistoryKillTests)/*"
