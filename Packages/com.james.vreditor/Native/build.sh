#!/usr/bin/env bash
# Builds libvreditor.so and copies it into Plugins/Linux/x86_64.
# Build dir is Native/.build (dot-folders are ignored by Unity's importer).
# Unity keeps preloaded native plugins loaded: restart the Editor after rebuilding.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BUILD="$HERE/.build"
OUT="$HERE/../Plugins/Linux/x86_64"

GEN=()
command -v ninja >/dev/null && GEN=(-G Ninja)

cmake -S "$HERE" -B "$BUILD" "${GEN[@]}" -DCMAKE_BUILD_TYPE=Release "$@"
cmake --build "$BUILD" --parallel

# Never write into the existing file: a running Unity has it mmapped and would crash.
# Copy beside it and rename over it (new inode); the running editor keeps the old one.
cp -f "$BUILD/libvreditor.so" "$OUT/.libvreditor.so.tmp"
mv -f "$OUT/.libvreditor.so.tmp" "$OUT/libvreditor.so"
echo "[VREditor] Installed $OUT/libvreditor.so"

if ! ldd "$OUT/libvreditor.so" | grep -q "libopenvr_api.so => $OUT\|libopenvr_api.so => .*/Plugins/Linux/x86_64"; then
  echo "[VREditor] WARNING: libopenvr_api.so does not resolve next to libvreditor.so:" >&2
  ldd "$OUT/libvreditor.so" | grep openvr >&2 || true
fi
echo "[VREditor] Restart Unity for the new native plugin to load."
