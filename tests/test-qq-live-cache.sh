#!/bin/bash
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
output="$root/artifacts/tests/qq-live-cache"
mkdir -p "$output"
xcrun swiftc -swift-version 5 -O -module-cache-path "${TMPDIR:-/tmp}/miplay-qq-swift-cache" \
  "$root/tests/probes/qq-cache/QQMusicLiveCacheSnapshot.swift" "$root/tests/qq-live-cache/main.swift" \
  -o "$output/test-live-cache"
"$output/test-live-cache"
xcrun swiftc -swift-version 5 -O -module-cache-path "${TMPDIR:-/tmp}/miplay-qq-swift-cache" \
  "$root/tests/probes/qq-cache/QQMusicLiveCacheSnapshot.swift" \
  "$root/tests/probes/qq-cache/QQMusicCacheSnapshot.swift" \
  "$root/tests/probes/qq-cache/QQMusicQRCDecoder.swift" "$root/tests/probes/qq-cache-live/main.swift" \
  -o "$output/qq-live-decode"
