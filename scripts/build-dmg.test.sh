#!/usr/bin/env bash
# The mounted volume is "Install kcap". It wears the app icon, so a volume named kcap is
# the same name and icon as the app.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
tmp="$(mktemp -d)"; trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/bin" "$tmp/kcap.app"
cat > "$tmp/bin/dmgbuild" <<'EOF'
#!/usr/bin/env bash
printf '%s\0' "$@" > "$DMGBUILD_ARGS"
EOF
chmod +x "$tmp/bin/dmgbuild"
export PATH="$tmp/bin:$PATH" DMGBUILD_ARGS="$tmp/args"
bash "$here/build-dmg.sh" "$tmp/kcap.app" "$tmp/out.dmg" >/dev/null
args=()
while IFS= read -r -d '' arg; do args+=("$arg"); done < "$tmp/args"
n=${#args[@]}
[ "$n" -ge 2 ] || { echo "FAIL: dmgbuild got no arguments"; exit 1; }
volume="${args[$((n-2))]}"
out="${args[$((n-1))]}"
[ "$volume" = "Install kcap" ] || { echo "FAIL: volume is '$volume'"; exit 1; }
[ "$out" = "$tmp/out.dmg" ] || { echo "FAIL: output is '$out'"; exit 1; }
echo ok
