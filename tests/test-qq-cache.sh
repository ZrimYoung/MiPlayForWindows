#!/bin/bash
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
output="$root/artifacts/tests/qq-cache"
mkdir -p "$output"
decoder="$root/tests/probes/qq-cache/QQMusicQRCDecoder.swift"
reader="$root/tests/probes/qq-cache/QQMusicCacheSnapshot.swift"
cache="${TMPDIR:-/tmp}/miplay-qq-swift-cache"
xcrun swiftc -swift-version 5 -O -module-cache-path "$cache" "$decoder" \
  "$root/tests/qq-lyrics-decoder/main.swift" -o "$output/test-decoder"
"$output/test-decoder" "$root/tests/qq-lyrics-decoder/synthetic.json"
xcrun swiftc -swift-version 5 -O -module-cache-path "$cache" "$decoder" "$reader" \
  "$root/tests/probes/qq-cache/main.swift" -o "$output/qq-cache-probe"
xcrun swiftc -swift-version 5 -O -module-cache-path "$cache" "$decoder" "$reader" \
  "$root/tests/qq-cache/main.swift" -o "$output/test-cache"
"$output/test-cache" "$root/tests/qq-lyrics-decoder/synthetic.json" "$output/qq-cache-probe"
