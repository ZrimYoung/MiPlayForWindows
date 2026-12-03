import AppKit
import Combine

// Explicit live read check. Never captures/casts audio, controls playback,
// persists preferences, or prints song text/IDs/lyrics.
UserDefaults.standard.setVolatileDomain(["showSystemMedia": true, "readQQMusicLyrics": false,
    "readAppleMusicLyrics": false, "fetchAppleMusicArtwork": false], forName: UserDefaults.argumentDomain)
let monitor = NowPlayingMonitor(), lyrics = QQMusicLyrics()
var nonempty = 0, maximumBytes = 0, lateNonempty = 0, active = true, sourceQQ = false
lyrics.onUpdate = { update in
    if !update.lyrics.isEmpty {
        if active { nonempty += 1; maximumBytes = max(maximumBytes, update.lyrics.utf8.count) }
        else { lateNonempty += 1 }
    }
}
func refresh() {
    guard let item = monitor.item, item.bundleIdentifier == "com.tencent.QQMusicMac",
          let duration = item.duration, duration.isFinite, duration > 0, duration <= 86400 else { return }
    sourceQQ = true
    lyrics.refresh(expected: QQMusicLyricsTrack(title: item.title, artist: item.artist, album: item.album,
        durationMilliseconds: Int64((duration * 1000).rounded())),
        positionMilliseconds: item.position(at: Date()).map { Int64(($0 * 1000).rounded()) }, playing: item.playing)
}
func sockets() -> Int {
    let process = Process(), pipe = Pipe()
    process.executableURL = URL(fileURLWithPath: "/usr/sbin/lsof")
    process.arguments = ["-nP", "-a", "-p", String(ProcessInfo.processInfo.processIdentifier), "-iTCP", "-F", "n"]
    process.standardOutput = pipe; process.standardError = FileHandle.nullDevice
    guard (try? process.run()) != nil else { return -1 }
    let data = pipe.fileHandleForReading.readDataToEndOfFile(); process.waitUntilExit()
    return String(decoding: data, as: UTF8.self).components(separatedBy: .newlines).filter {
        $0.range(of: #"->127\.0\.0\.1:(19443|19444|49200|59300)$"#, options: .regularExpression) != nil
    }.count
}
monitor.start()
let timer = Timer(timeInterval: 0.5, repeats: true) { _ in refresh() }
RunLoop.main.add(timer, forMode: .common)
let start = Date(), deadline = start.addingTimeInterval(30)
while Date() < deadline && (maximumBytes == 0 || Date().timeIntervalSince(start) < 6) {
    RunLoop.main.run(until: Date().addingTimeInterval(0.05))
}
let before = sockets()
timer.invalidate(); active = false
let resetting = Date(); lyrics.reset(); let resetMilliseconds = Date().timeIntervalSince(resetting) * 1000
monitor.stop()
RunLoop.main.run(until: Date().addingTimeInterval(1.5))
let after = sockets()
let result: [String: Any] = ["sourceQQ": sourceQQ, "lyricUpdates": nonempty, "maximumLRCBytes": maximumBytes,
    "resetMilliseconds": resetMilliseconds, "lateNonemptyCallbacks": lateNonempty,
    "qqConnectionsBeforeReset": before, "qqConnectionsAfterReset": after,
    "settingsPersisted": false, "playbackControlled": false, "audioCaptured": false]
print(String(decoding: try! JSONSerialization.data(withJSONObject: result, options: [.sortedKeys]), as: UTF8.self))
exit(sourceQQ && maximumBytes > 0 && after == 0 && lateNonempty == 0 && resetMilliseconds < 250 ? 0 : 1)
