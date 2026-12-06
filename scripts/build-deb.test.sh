#!/usr/bin/env bash
# A prerelease must sort below its release, or apt never upgrades a beta to the final: dpkg reads a
# hyphen as the start of a Debian revision and a tilde as "before". The desktop entry must claim kcap:
# links and pass the link to the app, or a kcap web page hands its items to nothing.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
tmp="$(mktemp -d)"; trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/app"; printf '#!/bin/sh\n' > "$tmp/app/kcap-desktop"; chmod +x "$tmp/app/kcap-desktop"
bash "$here/build-deb.sh" "$tmp/app" "1.4.0-beta.2+abc" "$tmp/out.deb" >/dev/null
version="$(dpkg-deb -f "$tmp/out.deb" Version)"
[ "$version" = "1.4.0~beta.2" ] && dpkg --compare-versions "$version" lt 1.4.0 \
  || { echo "FAIL: prerelease version is $version (want 1.4.0~beta.2, below 1.4.0)"; exit 1; }
mkdir "$tmp/root"; dpkg-deb -x "$tmp/out.deb" "$tmp/root"
entry="$tmp/root/usr/share/applications/kcap-desktop.desktop"
grep -qx 'MimeType=x-scheme-handler/kcap;' "$entry" && grep -qx 'Exec=kcap-desktop %u' "$entry" \
  || { echo "FAIL: the desktop entry does not open kcap: links"; cat "$entry"; exit 1; }
echo ok
