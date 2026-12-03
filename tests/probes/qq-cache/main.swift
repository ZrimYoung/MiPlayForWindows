import Foundation

// Explicit snapshot + numeric ID only. No home-directory discovery, permission
// prompts, player automation, title matching, network access or lyric logging.
func emit(_ values: [String: Any], exitCode: Int32) -> Never {
    let data = try! JSONSerialization.data(withJSONObject: values, options: [.sortedKeys])
    FileHandle.standardOutput.write(data); FileHandle.standardOutput.write(Data([10]))
    exit(exitCode)
}
let arguments = Array(CommandLine.arguments.dropFirst())
if arguments == ["--help"] {
    print("qq-cache-probe --database /absolute/path/to/snapshot.sqlite --song-id NUMERIC_ID --duration SECONDS")
    print("Reads an explicitly supplied stable snapshot; refuses WAL/SHM/journal sidecars. Outputs counts only.")
    print("A manual ID is not proof of the currently playing song. Nothing is forwarded to a receiver.")
    exit(0)
}
var options: [String: String] = [:]
guard arguments.count == 6 else { emit(["status": "invalid_arguments", "hint": "use --help"], exitCode: 2) }
for index in stride(from: 0, to: arguments.count, by: 2) {
    let name = arguments[index]
    guard ["--database", "--song-id", "--duration"].contains(name), options[name] == nil else {
        emit(["status": "invalid_arguments", "hint": "use --help"], exitCode: 2)
    }
    options[name] = arguments[index + 1]
}
guard let path = options["--database"], (path as NSString).isAbsolutePath,
      let id = options["--song-id"], let durationText = options["--duration"], let duration = Double(durationText) else {
    emit(["status": "invalid_arguments", "hint": "use --help"], exitCode: 2)
}
do {
    let document = try QQMusicCacheSnapshot.read(database: URL(fileURLWithPath: path), songID: id, duration: duration)
    emit(["status": "explicit_id_cache_decoded", "currentTrackVerified": false, "forwardingEnabled": false,
          "source": "qq_client_cache_snapshot", "timedLines": document.lines.count,
          "timedWords": document.lines.reduce(0) { $0 + $1.words.count }, "lrcBytes": document.lrc.utf8.count,
          "fitsCurrentTransportLimit": document.lrc.utf8.count <= 16 * 1024,
          "firstLineStartMilliseconds": document.lines.first?.startMilliseconds ?? 0,
          "lastLineEndMilliseconds": document.lines.map { $0.startMilliseconds + $0.durationMilliseconds }.max() ?? 0], exitCode: 0)
} catch let failure as QQMusicCacheSnapshot.Failure {
    emit(["status": failure.rawValue, "currentTrackVerified": false, "forwardingEnabled": false], exitCode: 1)
} catch {
    emit(["status": "snapshot_unavailable", "currentTrackVerified": false, "forwardingEnabled": false], exitCode: 1)
}
