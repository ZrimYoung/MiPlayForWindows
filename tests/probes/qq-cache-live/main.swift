import Foundation

// Explicit stdin request only. No path discovery, account access, media control,
// title search or forwarding. A cache decode does not verify the current song.
func emit(_ value: [String: Any], code: Int32) -> Never {
    let data = try! JSONSerialization.data(withJSONObject: value, options: [.sortedKeys])
    FileHandle.standardOutput.write(data); FileHandle.standardOutput.write(Data([10]))
    exit(code)
}
guard let requestData = try? FileHandle.standardInput.read(upToCount: 8193), requestData.count <= 8192,
      let request = (try? JSONSerialization.jsonObject(with: requestData)) as? [String: Any],
      let path = request["database"] as? String, let songID = request["songID"] as? String,
      let duration = (request["duration"] as? NSNumber)?.doubleValue,
      duration.isFinite, duration > 0, duration <= 86400 else {
    emit(["status": "invalid_explicit_request"], code: 2)
}
do {
    let blob = try QQMusicLiveCacheSnapshot.archivedEntry(databasePath: path, songID: songID)
    guard let hex = QQMusicCacheSnapshot.archivedString(blob) else {
        emit(["status": "unsupported_string_archive", "archiveBytes": blob.count], code: 1)
    }
    guard let document = QQMusicQRCDecoder.decode(hex: hex, duration: duration) else {
        emit(["status": "qrc_decode_unavailable", "archiveBytes": blob.count], code: 1)
    }
    emit(["status": "explicit_candidate_cache_decoded", "currentTrackVerified": false, "forwardingEnabled": false,
          "timedLines": document.lines.count, "timedWords": document.lines.reduce(0) { $0 + $1.words.count },
          "lrcBytes": document.lrc.utf8.count, "fitsTransportLimit": document.lrc.utf8.count <= 16384,
          "firstLineStartMilliseconds": document.lines.first?.startMilliseconds ?? 0,
          "lastLineEndMilliseconds": document.lines.map { $0.startMilliseconds + $0.durationMilliseconds }.max() ?? 0], code: 0)
} catch let failure as QQMusicLiveCacheSnapshot.Failure {
    emit(["status": failure.rawValue, "currentTrackVerified": false, "forwardingEnabled": false], code: 1)
} catch {
    emit(["status": "cache_unavailable", "currentTrackVerified": false, "forwardingEnabled": false], code: 1)
}
