#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
VECTORS_PATH="${1:-$SCRIPT_DIR/../docs/test-vectors.json}"
MODULE_CACHE="${TMPDIR:-/tmp}/saywarp-swift-module-cache"
TMP_DIR="${TMPDIR:-/tmp}/saywarp-selftest-$$"

mkdir -p "$MODULE_CACHE" "$TMP_DIR"
trap 'rm -rf "$TMP_DIR"' EXIT

swiftc \
  -O \
  -module-cache-path "$MODULE_CACHE" \
  -framework Foundation \
  -framework Security \
  "$SCRIPT_DIR/Sources/Crypto.swift" \
  "$SCRIPT_DIR/SelfTest.swift" \
  -o "$TMP_DIR/SayWarpSelfTest"

"$TMP_DIR/SayWarpSelfTest" "$VECTORS_PATH"
