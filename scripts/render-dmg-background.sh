#!/usr/bin/env bash
# Renders the committed disk-image artwork in scripts/dmg: background.svg into background.tiff,
# a 1x + 2x pair Finder picks from by display density, and volume-icon.svg into volume-icon.icns.
# Needs rsvg-convert (brew install librsvg) and macOS's tiffutil and iconutil; CI never runs it.
set -euo pipefail
dir="$(cd "$(dirname "$0")" && pwd)/dmg"

command -v rsvg-convert >/dev/null || { echo "rsvg-convert not found (brew install librsvg)" >&2; exit 1; }
command -v tiffutil >/dev/null || { echo "tiffutil not found (macOS only)" >&2; exit 1; }
command -v iconutil >/dev/null || { echo "iconutil not found (macOS only)" >&2; exit 1; }

work="$(mktemp -d)"; trap 'rm -rf "$work"' EXIT
rsvg-convert -w 640 -h 480 "$dir/background.svg" -o "$work/background.png"
rsvg-convert -w 1280 -h 960 "$dir/background.svg" -o "$work/background@2x.png"
tiffutil -cathidpicheck "$work/background.png" "$work/background@2x.png" -out "$dir/background.tiff" 2>/dev/null

iconset="$work/volume-icon.iconset"
mkdir -p "$iconset"
for size in 16 32 128 256 512; do
  rsvg-convert -w "$size" -h "$size" "$dir/volume-icon.svg" -o "$iconset/icon_${size}x${size}.png"
  rsvg-convert -w $((size * 2)) -h $((size * 2)) "$dir/volume-icon.svg" -o "$iconset/icon_${size}x${size}@2x.png"
done
iconutil -c icns "$iconset" -o "$dir/volume-icon.icns"
echo "rendered $dir/background.tiff and $dir/volume-icon.icns"
