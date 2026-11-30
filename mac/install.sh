#!/usr/bin/env bash
set -euo pipefail

REPO="CapriceStarStudio/SayWarp"
ASSET_NAME="SayWarp-macOS-Universal.dmg"
DOWNLOAD_URL="https://github.com/${REPO}/releases/latest/download/${ASSET_NAME}"
DEST_DIR="/Applications"
DEST_APP="${DEST_DIR}/SayWarp.app"

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "[SayWarp] This installer is for macOS only."
  exit 1
fi

TMP_DIR="$(mktemp -d)"
DMG_PATH="${TMP_DIR}/${ASSET_NAME}"
MOUNT_DIR="${TMP_DIR}/mnt"
mkdir -p "${MOUNT_DIR}"

cleanup() {
  if mount | grep -q "on ${MOUNT_DIR} "; then
    hdiutil detach "${MOUNT_DIR}" -quiet >/dev/null 2>&1 || true
  fi
  rm -rf "${TMP_DIR}"
}
trap cleanup EXIT

echo "[SayWarp] Downloading latest release from GitHub..."
curl -fL --progress-bar "${DOWNLOAD_URL}" -o "${DMG_PATH}"

echo "[SayWarp] Mounting ${ASSET_NAME}..."
hdiutil attach "${DMG_PATH}" -nobrowse -quiet -mountpoint "${MOUNT_DIR}"

if [[ ! -d "${MOUNT_DIR}/SayWarp.app" ]]; then
  echo "[SayWarp] Error: SayWarp.app not found inside downloaded DMG."
  exit 1
fi

if pgrep -x "SayWarp" >/dev/null 2>&1; then
  echo "[SayWarp] Closing running SayWarp instance..."
  pkill -x "SayWarp" || true
  sleep 0.5
fi

echo "[SayWarp] Installing to ${DEST_APP}..."
if [[ -w "${DEST_DIR}" ]]; then
  rm -rf "${DEST_APP}"
  ditto "${MOUNT_DIR}/SayWarp.app" "${DEST_APP}"
  xattr -cr "${DEST_APP}"
else
  sudo rm -rf "${DEST_APP}"
  sudo ditto "${MOUNT_DIR}/SayWarp.app" "${DEST_APP}"
  sudo xattr -cr "${DEST_APP}"
fi

echo "[SayWarp] Installed successfully! Launching SayWarp..."
open "${DEST_APP}"
