import Foundation
import SQLite3

var checks = 0
func check(_ condition: Bool, _ message: String) {
    checks += 1
    if !condition { fputs("FAIL: \(message)\n", stderr); exit(1) }
}
func rejected(_ expected: QQMusicCacheSnapshot.Failure, _ operation: () throws -> Void) {
    do { try operation(); check(false, "Expected \(expected.rawValue)") }
    catch let actual as QQMusicCacheSnapshot.Failure { check(actual == expected, "Failure must be \(expected.rawValue), was \(actual.rawValue)") }
    catch { check(false, "Unexpected error type") }
}
do {
let root = FileManager.default.temporaryDirectory.appendingPathComponent("qq-cache-tests-" + UUID().uuidString)
try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
defer { try? FileManager.default.removeItem(at: root) }
let fixtureURL = URL(fileURLWithPath: CommandLine.arguments[1])
let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: fixtureURL)) as! [String: Any]
let hex = fixture["hex"] as! String, duration = (fixture["duration"] as! NSNumber).doubleValue
let blob = try NSKeyedArchiver.archivedData(withRootObject: hex, requiringSecureCoding: true)
check(QQMusicCacheSnapshot.archivedString(blob) == hex, "Decode the actual Foundation root-string archive shape structurally")

func makeDatabase(_ name: String, entries: [(String, Data)], wal: Bool = false, unique: Bool = true) throws -> URL {
    let url = root.appendingPathComponent(name)
    var db: OpaquePointer?
    guard sqlite3_open(url.path, &db) == SQLITE_OK else { fatalError("Could not create synthetic database") }
    defer { sqlite3_close(db) }
    if wal { check(sqlite3_exec(db, "PRAGMA journal_mode=WAL", nil, nil, nil) == SQLITE_OK, "Create synthetic WAL fixture") }
    let keyType = unique ? "TEXT PRIMARY KEY COLLATE NOCASE" : "TEXT COLLATE NOCASE"
    check(sqlite3_exec(db, "CREATE TABLE Cache(keyId \(keyType),createTime INTEGER,accessTime INTEGER,type INTEGER,data BLOB,size INTEGER)", nil, nil, nil) == SQLITE_OK, "Create synthetic QQ-shaped cache")
    var statement: OpaquePointer?
    check(sqlite3_prepare_v2(db, "INSERT INTO Cache VALUES(?1,0,0,3,?2,0)", -1, &statement, nil) == SQLITE_OK, "Prepare fixture insert")
    defer { sqlite3_finalize(statement) }
    let transient = unsafeBitCast(-1, to: sqlite3_destructor_type.self)
    for (key, bytes) in entries {
        sqlite3_reset(statement); sqlite3_clear_bindings(statement)
        sqlite3_bind_text(statement, 1, key, -1, transient)
        _ = bytes.withUnsafeBytes { sqlite3_bind_blob(statement, 2, $0.baseAddress, Int32(bytes.count), transient) }
        check(sqlite3_step(statement) == SQLITE_DONE, "Insert synthetic entry")
    }
    return url
}

let database = try makeDatabase("cache %#?.sqlite", entries: [("12345.qrc", blob), ("12346.QRC", blob), ("54321.qrc", Data("not a plist".utf8))])
let original = try Data(contentsOf: database)
let originalNames = try FileManager.default.contentsOfDirectory(atPath: root.path).sorted()
try FileManager.default.setAttributes([.posixPermissions: 0o444], ofItemAtPath: database.path)
let document = try QQMusicCacheSnapshot.read(database: database, songID: "12345", duration: duration)
check(document.lrc == fixture["expectedLRC"] as? String, "Database to archived string to QQ decrypt to exact timed LRC")
check(document.lines.count == fixture["lineCount"] as? Int, "Preserve synthetic line count")
check(document.lines.reduce(0, { $0 + $1.words.count }) == fixture["wordCount"] as? Int, "Preserve word timing")
check(try Data(contentsOf: database) == original, "Read does not change database bytes")
check(try FileManager.default.contentsOfDirectory(atPath: root.path).sorted() == originalNames, "Read creates no WAL, SHM or journal")
for id in ["", "0", "01", "-1", "12345 OR 1=1", "../12345", "12345.qrc", "12345?mode=rw", "9223372036854775808", "１２３４５", "005MabcMID", UUID().uuidString] {
    rejected(.invalidSongID) { _ = try QQMusicCacheSnapshot.read(database: database, songID: id, duration: duration) }
}
for time in [Double.nan, Double.infinity, 0, -1, 86401] {
    rejected(.invalidDuration) { _ = try QQMusicCacheSnapshot.read(database: database, songID: "12345", duration: time) }
}
rejected(.missing) { _ = try QQMusicCacheSnapshot.read(database: database, songID: "12346", duration: duration) }
rejected(.missing) { _ = try QQMusicCacheSnapshot.read(database: database, songID: "99999", duration: duration) }
rejected(.invalidArchive) { _ = try QQMusicCacheSnapshot.read(database: database, songID: "54321", duration: duration) }
rejected(.inaccessible) { _ = try QQMusicCacheSnapshot.read(database: root.appendingPathComponent("missing.sqlite"), songID: "12345", duration: duration) }

for suffix in ["-wal", "-shm", "-journal"] {
    let sidecar = URL(fileURLWithPath: database.path + suffix)
    try Data().write(to: sidecar)
    rejected(.activeSidecars) { _ = try QQMusicCacheSnapshot.read(database: database, songID: "12345", duration: duration) }
    try FileManager.default.removeItem(at: sidecar)
}
// A real open WAL connection has data not yet checkpointed into the main file.
// The snapshot reader must refuse it, rather than returning stale main-DB data.
let liveURL = root.appendingPathComponent("live-wal.sqlite")
var liveDB: OpaquePointer?
check(sqlite3_open(liveURL.path, &liveDB) == SQLITE_OK, "Open test-owned live WAL database")
defer { sqlite3_close(liveDB) }
check(sqlite3_exec(liveDB, "PRAGMA journal_mode=WAL; CREATE TABLE Cache(keyId TEXT,data BLOB); INSERT INTO Cache VALUES('12345.qrc',X'00');", nil, nil, nil) == SQLITE_OK, "Write actual pending WAL frames")
let walURL = URL(fileURLWithPath: liveURL.path + "-wal")
let liveBytes = try Data(contentsOf: liveURL), walBytes = try Data(contentsOf: walURL)
check(!walBytes.isEmpty, "Live fixture has uncheckpointed data")
rejected(.activeSidecars) { _ = try QQMusicCacheSnapshot.read(database: liveURL, songID: "12345", duration: duration) }
check(try Data(contentsOf: liveURL) == liveBytes && Data(contentsOf: walURL) == walBytes, "Refusing live cache leaves main DB and WAL unchanged")
let checkpointed = try makeDatabase("checkpointed.sqlite", entries: [("12345.qrc", blob)], wal: true)
// Apple's SQLite may retain empty sidecars after close. This is a test-owned,
// closed database; remove only a checkpointed (empty) WAL before snapshot use.
if FileManager.default.fileExists(atPath: checkpointed.path + "-wal") {
    check(try Data(contentsOf: URL(fileURLWithPath: checkpointed.path + "-wal")).isEmpty,
          "Synthetic WAL must be checkpointed before removing its sidecars")
}
for suffix in ["-wal", "-shm"] {
    let url = URL(fileURLWithPath: checkpointed.path + suffix)
    if FileManager.default.fileExists(atPath: url.path) { try FileManager.default.removeItem(at: url) }
}
let checkpointedBytes = try Data(contentsOf: checkpointed)
check(try QQMusicCacheSnapshot.read(database: checkpointed, songID: "12345", duration: duration).lrc == document.lrc, "Read closed checkpointed WAL database without sidecars")
check(try Data(contentsOf: checkpointed) == checkpointedBytes, "Checkpointed database unchanged")
check(!FileManager.default.fileExists(atPath: checkpointed.path + "-wal") && !FileManager.default.fileExists(atPath: checkpointed.path + "-shm"), "Immutable read does not recreate removed WAL/SHM")

let duplicate = try makeDatabase("duplicate.sqlite", entries: [("12345.qrc", blob), ("12345.qrc", blob)], unique: false)
rejected(.invalidEntry) { _ = try QQMusicCacheSnapshot.read(database: duplicate, songID: "12345", duration: duration) }
let oversized = try makeDatabase("oversized.sqlite", entries: [("12345.qrc", Data(repeating: 65, count: QQMusicCacheSnapshot.maxArchiveBytes + 1))])
rejected(.invalidEntry) { _ = try QQMusicCacheSnapshot.read(database: oversized, songID: "12345", duration: duration) }
let badHex = try NSKeyedArchiver.archivedData(withRootObject: "ZZZZZZZZZZZZZZZZ", requiringSecureCoding: true)
let invalid = try makeDatabase("invalid-qrc.sqlite", entries: [("12345.qrc", badHex)])
rejected(.invalidQRC) { _ = try QQMusicCacheSnapshot.read(database: invalid, songID: "12345", duration: duration) }

let plain = try PropertyListSerialization.data(fromPropertyList: ["text": hex], format: .binary, options: 0)
check(QQMusicCacheSnapshot.archivedString(plain) == nil, "A normal plist is not an archived root string")
let archiveData = try NSKeyedArchiver.archivedData(withRootObject: Data(hex.utf8), requiringSecureCoding: true)
check(QQMusicCacheSnapshot.archivedString(archiveData) == nil, "Do not unarchive Data or arbitrary objects")
let archiveArray = try NSKeyedArchiver.archivedData(withRootObject: [hex], requiringSecureCoding: true)
check(QQMusicCacheSnapshot.archivedString(archiveArray) == nil, "Do not search arrays for a plausible string")
let archiveShape: [String: Any] = ["$archiver": "NSKeyedArchiver", "$version": 100000,
    "$objects": ["$null", hex], "$top": ["root": ["CF$UID": 0]]]
let wrongReference = try PropertyListSerialization.data(fromPropertyList: archiveShape, format: .binary, options: 0)
check(QQMusicCacheSnapshot.archivedString(wrongReference) == nil, "Respect the root reference instead of choosing any string")
var forgedArchive = archiveShape
forgedArchive["$top"] = ["root": ["CF$UID": 1]]
let forgedReference = try PropertyListSerialization.data(fromPropertyList: forgedArchive, format: .binary, options: 0)
check(QQMusicCacheSnapshot.archivedString(forgedReference) == nil, "An ordinary dictionary must not impersonate an archive UID")
check(QQMusicCacheSnapshot.archivedString(Data(repeating: 65, count: QQMusicCacheSnapshot.maxArchiveBytes + 1)) == nil, "Cap archived bytes")

let probe = CommandLine.arguments[2]
func runProbe(_ arguments: [String]) throws -> (Int32, [String: Any]) {
    let child = Process(), output = Pipe()
    child.executableURL = URL(fileURLWithPath: probe); child.arguments = arguments
    child.standardOutput = output; child.standardError = FileHandle.nullDevice
    try child.run()
    let result = output.fileHandleForReading.readDataToEndOfFile()
    child.waitUntilExit()
    check(result.count < 2048, "Probe emits bounded statistics")
    return (child.terminationStatus, (try JSONSerialization.jsonObject(with: result)) as! [String: Any])
}
let (code, summary) = try runProbe(["--database", database.path, "--song-id", "12345", "--duration", String(duration)])
check(code == 0 && summary["status"] as? String == "explicit_id_cache_decoded", "Probe validates synthetic cache end to end")
check(summary["currentTrackVerified"] as? Bool == false && summary["forwardingEnabled"] as? Bool == false, "Manual ID never claims live verification or forwarding")
check(summary["fitsCurrentTransportLimit"] as? Bool == true && summary["firstLineStartMilliseconds"] as? Int == 1000,
      "Report timing and existing transport budget without logging the content")
check(summary["lyrics"] == nil && summary["hex"] == nil && summary["database"] == nil, "Probe does not log lyrics, ciphertext or private paths")
let (badCode, badSummary) = try runProbe(["--database", database.path, "--song-id", "uuid-not-a-song-id", "--duration", "120"])
check(badCode == 1 && badSummary["status"] as? String == "invalid_song_id", "CLI rejects nonnumeric system-media IDs")
let (emptyCode, _) = try runProbe([])
check(emptyCode == 2, "CLI never discovers or opens a default private cache")
print("QQ read-only snapshot checks passed: \(checks)")
} catch {
    fputs("QQ cache test failed after \(checks) checks: \(error)\n", stderr)
    exit(1)
}
