#!/bin/bash
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
output="$root/artifacts/tests/qq-lyrics-state"
mkdir -p "$output"
xcrun swiftc -swift-version 5 -O -module-cache-path "${TMPDIR:-/tmp}/miplay-qq-lyrics-state-cache" \
  "$root/native/macos/App/QQMusicLyricsProtocol.swift" "$root/native/macos/App/QQMusicLyricsState.swift" \
  "$root/tests/qq-lyrics-state/main.swift" -o "$output/test-state"
"$output/test-state"
