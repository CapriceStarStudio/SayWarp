#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
APP_PATH="$SCRIPT_DIR/SayWarp.app"
OUT_DMG="${1:-$SCRIPT_DIR/SayWarp-macOS-Universal.dmg}"
STAGE_DIR="${TMPDIR:-/tmp}/saywarp-dmg-stage-$$"

if [[ ! -d "$APP_PATH" ]]; then
  echo "未找到 $APP_PATH，先自动编译 Universal 应用..."
  UNIVERSAL=1 "$SCRIPT_DIR/build.sh"
fi

rm -rf "$STAGE_DIR" "$OUT_DMG"
mkdir -p "$STAGE_DIR" "$(dirname "$OUT_DMG")"
trap 'rm -rf "$STAGE_DIR"' EXIT

cp -R "$APP_PATH" "$STAGE_DIR/SayWarp.app"
ln -s /Applications "$STAGE_DIR/Applications"

echo "正在封装 macOS 安装镜像: $OUT_DMG ..."
hdiutil create \
  -volname "SayWarp" \
  -srcfolder "$STAGE_DIR" \
  -ov \
  -format UDZO \
  -imagekey zlib-level=9 \
  "$OUT_DMG" >/dev/null

echo "DMG 打包完成: $OUT_DMG"
ls -lh "$OUT_DMG"
