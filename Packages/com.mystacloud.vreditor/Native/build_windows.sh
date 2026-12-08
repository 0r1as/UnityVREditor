#!/usr/bin/env bash
# Cross-builds vreditor.dll (Windows x64) with mingw-w64 and copies it into Plugins/Windows/x86_64.
# Needs: mingw-w64-gcc, Vulkan headers (vulkan-headers), Unity's PluginAPI headers.
# The C++ runtime is linked statically, so the DLL only depends on Windows and openvr_api.dll.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUT="$HERE/../Plugins/Windows/x86_64"
PLUGINAPI="${UNITY_PLUGINAPI_DIR:-$HOME/Unity/Hub/Editor/6000.6.10f1/Editor/Data/PluginAPI}"
BUILD="$HERE/.build-windows"
mkdir -p "$BUILD/include"
# Only the Vulkan headers from the host (never its libc headers).
ln -sfn /usr/include/vulkan "$BUILD/include/vulkan"
[ -d /usr/include/vk_video ] && ln -sfn /usr/include/vk_video "$BUILD/include/vk_video"

x86_64-w64-mingw32-g++ -std=c++17 -O2 -shared -DNDEBUG \
  -Wall -Wextra -Wno-unused-parameter -Wno-cast-function-type \
  -I"$PLUGINAPI" -I"$HERE/third_party/openvr" -I"$BUILD/include" \
  "$HERE/src/vreditor.cpp" "$HERE/src/capture.cpp" "$HERE/src/gamepad.cpp" "$OUT/openvr_api.dll" \
  -lgdi32 -ldwmapi \
  -static -static-libgcc -static-libstdc++ \
  -s -o "$BUILD/vreditor.dll"

cp -f "$BUILD/vreditor.dll" "$OUT/.vreditor.dll.tmp"
mv -f "$OUT/.vreditor.dll.tmp" "$OUT/vreditor.dll"
echo "Built $OUT/vreditor.dll"
