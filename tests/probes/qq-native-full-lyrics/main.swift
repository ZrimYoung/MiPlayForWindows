import AppKit
import Combine

// Manual live verification only: no audio capture, player control, persisted
// preference, song/ID/path/lyric output. Caller keeps QQ playing normally.
UserDefaults.standard.setVolatileDomain(["showSystemMedia": true, "readQQMusicLyrics": true,
    "readAppleMusicLyrics": false, "fetchAppleMusicArtwork": false], forName: UserDefaults.argumentDomain)
let monitor = NowPlayingMonitor()
var updates = 0, maximumLines = 0, maximumBytes = 0, late = 0, observing = true, sourceQQ = false
let subscription = monitor.$item.sink { item in
    guard item?.bundleIdentifier == "com.tencent.QQMusicMac" else { return }
    sourceQQ = true
    guard let text = item?.lyrics, !text.isEmpty else { return }
    if !observing { late += 1; return }
    updates += 1
    maximumLines = max(maximumLines, text.split(separator: "\n").count)
    maximumBytes = max(maximumBytes, text.utf8.count)
}
func sockets() -> Int {
    let process = Process(), pipe = Pipe()
    process.executableURL = URL(fileURLWithPath: "/usr/sbin/lsof")
    process.arguments = ["-nP", "-a", "-p", String(ProcessInfo.processInfo.processIdentifier), "-iTCP", "-F", "n"]
    process.standardOutput = pipe; process.standardError = FileHandle.nullDevice
    do { try process.run() } catch { return -1 }
    let data = pipe.fileHandleForReading.readDataToEndOfFile(); process.waitUntilExit()
    return String(decoding: data, as: UTF8.self).components(separatedBy: .newlines).filter {
        $0.range(of: #"->127\.0\.0\.1:(19443|19444|49200|59300)$"#, options: .regularExpression) != nil
    }.count
}
let seconds = min(120, max(10, CommandLine.arguments.dropFirst().first.flatMap(Double.init) ?? 40))
monitor.start()
let start = Date(), deadline = start.addingTimeInterval(seconds)
while Date() < deadline && (maximumLines < 2 || Date().timeIntervalSince(start) < 12) {
    RunLoop.main.run(until: Date().addingTimeInterval(0.05))
}
let status = monitor.qqLyricsStatus, before = sockets()
observing = false
let stopping = Date(); monitor.stop(); let stopMilliseconds = Date().timeIntervalSince(stopping) * 1000
RunLoop.main.run(until: Date().addingTimeInterval(1.5))
let after = sockets()
subscription.cancel()
let result: [String: Any] = ["sourceQQ": sourceQQ, "fullSongObserved": maximumLines > 1,
    "nonemptyUpdates": updates, "maximumTimedLines": maximumLines, "maximumLRCBytes": maximumBytes,
    "status": status, "stopMilliseconds": stopMilliseconds, "lateNonemptyUpdates": late,
    "QQConnectionsBeforeStop": before, "QQConnectionsAfterStop": after,
    "settingsPersisted": false, "playbackControlled": false, "audioCaptured": false]
print(String(decoding: try! JSONSerialization.data(withJSONObject: result, options: [.sortedKeys]), as: UTF8.self))
exit(sourceQQ && maximumLines > 1 && after == 0 && late == 0 ? 0 : 1)
