#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
APP_DIR="$SCRIPT_DIR/SayWarp.app"
MACOS_DIR="$APP_DIR/Contents/MacOS"
RES_DIR="$APP_DIR/Contents/Resources"
BIN_PATH="$MACOS_DIR/SayWarp"
MODULE_CACHE="${TMPDIR:-/tmp}/saywarp-swift-module-cache"
BUILD_TMP="${TMPDIR:-/tmp}/saywarp-build-$$"

mkdir -p "$MACOS_DIR" "$RES_DIR" "$MODULE_CACHE" "$BUILD_TMP"
trap 'rm -rf "$BUILD_TMP"' EXIT

SOURCES=(
  "$SCRIPT_DIR/Sources/Crypto.swift"
  "$SCRIPT_DIR/Sources/Config.swift"
  "$SCRIPT_DIR/Sources/LaunchAtLogin.swift"
  "$SCRIPT_DIR/Sources/FocusMonitor.swift"
  "$SCRIPT_DIR/Sources/PasteHelper.swift"
  "$SCRIPT_DIR/Sources/CatStatusIcon.swift"
  "$SCRIPT_DIR/Sources/NetworkClient.swift"
  "$SCRIPT_DIR/Sources/main.swift"
)

COMMON_FLAGS=(
  -O
  -module-cache-path "$MODULE_CACHE"
  -framework AppKit
  -framework Foundation
  -framework Security
  -framework ApplicationServices
)

if [[ "${UNIVERSAL:-1}" == "1" ]]; then
  echo "正在构建 SayWarp macOS Universal 通用包 (arm64 + x86_64)..."
  swiftc -target arm64-apple-macosx13.0 "${COMMON_FLAGS[@]}" "${SOURCES[@]}" -o "$BUILD_TMP/SayWarp-arm64"
  swiftc -target x86_64-apple-macosx13.0 "${COMMON_FLAGS[@]}" "${SOURCES[@]}" -o "$BUILD_TMP/SayWarp-x86_64"
  lipo -create "$BUILD_TMP/SayWarp-arm64" "$BUILD_TMP/SayWarp-x86_64" -output "$BIN_PATH"
else
  echo "正在构建 SayWarp 本机架构 macOS 应用..."
  swiftc "${COMMON_FLAGS[@]}" "${SOURCES[@]}" -o "$BIN_PATH"
fi

# 若存在高清 PNG 图标资源，自动生成 AppIcon.icns
ICON_PNG="$SCRIPT_DIR/Resources/AppIcon.png"
ICON_PLIST=""
if [[ -f "$ICON_PNG" ]]; then
  echo "正在打包 AppIcon.icns..."
  ICONSET="$BUILD_TMP/AppIcon.iconset"
  mkdir -p "$ICONSET"
  for sz in 16 32 128 256 512; do
    sips -s format png -z "$sz" "$sz" "$ICON_PNG" --out "$ICONSET/icon_${sz}x${sz}.png" >/dev/null
    sz2=$((sz * 2))
    sips -s format png -z "$sz2" "$sz2" "$ICON_PNG" --out "$ICONSET/icon_${sz}x${sz}@2x.png" >/dev/null
  done
  if ! iconutil -c icns "$ICONSET" -o "$RES_DIR/AppIcon.icns" 2>/dev/null; then
    python3 - "$ICONSET" "$RES_DIR/AppIcon.icns" << 'PYEOF'
import pathlib, struct, sys

iconset = pathlib.Path(sys.argv[1])
out_path = pathlib.Path(sys.argv[2])
entries = [
    (b"icp4", "icon_16x16.png"),
    (b"icp5", "icon_32x32.png"),
    (b"icp6", "icon_32x32@2x.png"),
    (b"ic07", "icon_128x128.png"),
    (b"ic08", "icon_256x256.png"),
    (b"ic09", "icon_512x512.png"),
    (b"ic10", "icon_512x512@2x.png"),
    (b"ic11", "icon_16x16@2x.png"),
    (b"ic12", "icon_32x32@2x.png"),
    (b"ic13", "icon_128x128@2x.png"),
    (b"ic14", "icon_256x256@2x.png"),
]
body = bytearray()
for tag, fname in entries:
    data = (iconset / fname).read_bytes()
    body += tag + struct.pack(">I", len(data) + 8) + data
out_path.write_bytes(b"icns" + struct.pack(">I", len(body) + 8) + body)
PYEOF
  fi
  ICON_PLIST=$'    <key>CFBundleIconFile</key>\n    <string>AppIcon</string>'
fi

cat > "$APP_DIR/Contents/Info.plist" << EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleExecutable</key>
    <string>SayWarp</string>
    <key>CFBundleIdentifier</key>
    <string>com.saywarp.mac</string>
    <key>CFBundleName</key>
    <string>SayWarp</string>
    <key>CFBundleDisplayName</key>
    <string>SayWarp</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleShortVersionString</key>
    <string>0.1.0</string>
    <key>CFBundleVersion</key>
    <string>1</string>
    <key>LSMinimumSystemVersion</key>
    <string>13.0</string>
    <key>LSUIElement</key>
    <true/>
    <key>NSHighResolutionCapable</key>
    <true/>
${ICON_PLIST}
</dict>
</plist>
EOF

chmod +x "$BIN_PATH"
codesign --force --deep --sign - "$APP_DIR" >/dev/null 2>&1 || true
echo "构建完成: $APP_DIR"
lipo -info "$BIN_PATH" || true
