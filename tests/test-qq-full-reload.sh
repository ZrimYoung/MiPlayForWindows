#!/bin/bash
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
output="$root/artifacts/tests/qq-full-reload"
mkdir -p "$output"
xcrun swiftc -swift-version 5 -O -module-cache-path "${TMPDIR:-/tmp}/miplay-qq-full-reload-swift-cache" \
  -framework AppKit \
  "$root/native/macos/App/QQMusicLyricsProtocol.swift" \
  "$root/native/macos/App/QQMusicPlaybackArchive.swift" \
  "$root/native/macos/App/QQMusicQRCDecoder.swift" \
  "$root/native/macos/App/QQMusicCacheSnapshot.swift" \
  "$root/native/macos/App/QQMusicLiveCacheSnapshot.swift" \
  "$root/native/macos/App/QQMusicFullCache.swift" \
  "$root/native/macos/App/QQMusicFullLyrics.swift" \
  "$root/tests/qq-full-reload/main.swift" -o "$output/test-full-reload"
"$output/test-full-reload"
