#!/bin/bash
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
output="$root/artifacts/tests/qq-full-cache"
mkdir -p "$output"
xcrun swiftc -swift-version 5 -O -module-cache-path "${TMPDIR:-/tmp}/miplay-qq-full-cache-swift-cache" \
  "$root/native/macos/App/QQMusicLyricsProtocol.swift" \
  "$root/native/macos/App/QQMusicQRCDecoder.swift" \
  "$root/native/macos/App/QQMusicCacheSnapshot.swift" \
  "$root/native/macos/App/QQMusicLiveCacheSnapshot.swift" \
  "$root/native/macos/App/QQMusicFullCache.swift" \
  "$root/tests/qq-full-cache/main.swift" -o "$output/test-full-cache"
"$output/test-full-cache" "$root/tests/qq-lyrics-decoder/synthetic.json"
