#!/bin/bash
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
output="$root/artifacts/tests/qq-native-full-lyrics"
mkdir -p "$output"
python3 "$root/scripts/prepare-desktop-webp.py" "$output"
bash "$root/native/macos/MediaRemote/build.sh" "$output"
cp "$root/native/macos/MediaRemote/observe.pl" "$output/observe-media.pl"
files=(NowPlayingMonitor AppleMusicLyrics AppleMusicArtwork AppleMusicCachedLyrics ArtworkSettings MediaSnapshot QQMusicLyricsProtocol QQMusicLyricsState QQMusicLyrics QQMusicPlaybackArchive QQMusicCacheSnapshot QQMusicLiveCacheSnapshot QQMusicQRCDecoder QQMusicFullCache QQMusicFullLyrics)
sources=()
for file in "${files[@]}"; do sources+=("$root/native/macos/App/$file.swift"); done
xcrun swiftc -swift-version 5 -O -module-cache-path "${TMPDIR:-/tmp}/miplay-swift-cache" \
  -framework AppKit -framework Network "${sources[@]}" "$root/tests/probes/qq-native-full-lyrics/main.swift" -o "$output/check"
if [[ "${1:-}" != "--build-only" ]]; then "$output/check" "${1:-40}"; fi
