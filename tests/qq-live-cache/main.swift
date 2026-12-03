import Foundation
import SQLite3
import Darwin

var checks = 0
var stage = "setup"
func check(_ value: Bool, _ message: String) {
    checks += 1
    if !value { fputs("FAIL: \(message)\n", stderr); exit(1) }
}
func rejects(_ expected: QQMusicLiveCacheSnapshot.Failure, _ operation: () throws -> Void) {
    do { try operation(); check(false, "Expected \(expected.rawValue)") }
    catch let failure as QQMusicLiveCacheSnapshot.Failure { check(failure == expected, "Expected \(expected.rawValue), got \(failure.rawValue)") }
    catch { check(false, "Unexpected error: \(error)") }
}
func execute(_ db: OpaquePointer, _ sql: String) {
    check(sqlite3_exec(db, sql, nil, nil, nil) == SQLITE_OK, "Create/update test-owned fixture")
}
func listing(_ folder: URL) throws -> [String: Data] {
    var result: [String: Data] = [:]
    for name in try FileManager.default.contentsOfDirectory(atPath: folder.path) {
        let url = folder.appendingPathComponent(name)
        if (try? url.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile) == true { result[name] = try Data(contentsOf: url) }
    }
    return result
}
do {
    // Foundation deliberately normalizes /private/var back to /var; use POSIX
    // realpath for a test source whose ancestor path really has no symlinks.
    guard let physical = realpath(FileManager.default.temporaryDirectory.path, nil) else { fatalError("Missing temporary root") }
    let physicalPath = String(cString: physical); free(physical)
    let root = URL(fileURLWithPath: physicalPath).appendingPathComponent("qq-live-tests-" + UUID().uuidString)
    try FileManager.default.createDirectory(at: root, withIntermediateDirectories: false)
    defer { try? FileManager.default.removeItem(at: root) }
    let sources = root.appendingPathComponent("sources"), copies = root.appendingPathComponent("copies")
    try FileManager.default.createDirectory(at: sources, withIntermediateDirectories: false)
    try FileManager.default.createDirectory(at: copies, withIntermediateDirectories: false)
    let source = sources.appendingPathComponent("live.sqlite")
    var writer: OpaquePointer?
    check(sqlite3_open(source.path, &writer) == SQLITE_OK, "Open synthetic source writer")
    let db = writer!
    defer { sqlite3_close(db) }
    execute(db, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE Cache(keyId TEXT PRIMARY KEY, data BLOB); INSERT INTO Cache VALUES('12345.qrc',X'00');")
    check(sqlite3_wal_checkpoint_v2(db, nil, SQLITE_CHECKPOINT_TRUNCATE, nil, nil) == SQLITE_OK, "Checkpoint schema before test row")
    execute(db, "UPDATE Cache SET data=X'01020304' WHERE keyId='12345.qrc'")
    let wal = URL(fileURLWithPath: source.path + "-wal")
    check(try Data(contentsOf: wal).count > 32, "Committed row remains in uncheckpointed WAL")
    let before = try listing(sources)
    let mainOnly = copies.appendingPathComponent("main-only.sqlite")
    try Data(contentsOf: source).write(to: mainOnly)
    var old: OpaquePointer?
    // Only this deliberate main-only demonstration uses immutable; the helper
    // must replay WAL on its writable private copy instead.
    var oldURL = URLComponents(url: mainOnly, resolvingAgainstBaseURL: false)!
    oldURL.queryItems = [URLQueryItem(name: "mode", value: "ro"), URLQueryItem(name: "immutable", value: "1")]
    check(sqlite3_open_v2(oldURL.string!, &old, SQLITE_OPEN_READONLY | SQLITE_OPEN_URI, nil) == SQLITE_OK, "Open test-owned main-only copy")
    var count: OpaquePointer?
    check(sqlite3_prepare_v2(old, "SELECT hex(data) FROM Cache WHERE keyId='12345.qrc'", -1, &count, nil) == SQLITE_OK && sqlite3_step(count) == SQLITE_ROW,
          "Read main-only fixture")
    check(String(cString: sqlite3_column_text(count, 0)) == "00", "Main file alone genuinely contains an older committed value")
    sqlite3_finalize(count); sqlite3_close(old)
    try FileManager.default.removeItem(at: mainOnly)
    stage = "live WAL copy"
    let result = try QQMusicLiveCacheSnapshot.archivedEntry(databasePath: source.path, songID: "12345", temporaryRoot: copies)
    check(result == Data([1, 2, 3, 4]), "Temporary copy replays uncheckpointed committed WAL")
    check(try listing(sources) == before, "Source DB/WAL/SHM bytes and names unchanged")
    check(try FileManager.default.contentsOfDirectory(atPath: copies.path).isEmpty, "Temporary files removed after success")
    stage = "private permissions"
    try QQMusicLiveCacheSnapshot.withDatabase(databasePath: source.path, temporaryRoot: copies) { snapshot in
        let folders = try FileManager.default.contentsOfDirectory(at: copies, includingPropertiesForKeys: nil)
        check(folders.count == 1, "Exactly one temporary snapshot directory")
        var mode = stat(); check(lstat(folders[0].path, &mode) == 0 && mode.st_mode & 0o777 == 0o700, "Private directory mode is 0700")
        let file = folders[0].appendingPathComponent("cache.sqlite")
        check(lstat(file.path, &mode) == 0 && mode.st_mode & 0o777 == 0o600, "Private database mode is 0600")
        check(sqlite3_exec(snapshot, "INSERT INTO Cache VALUES('777.qrc', X'07')", nil, nil, nil) == SQLITE_READONLY,
              "Query-only copy rejects write statements")
    }
    stage = "rejections"
    rejects(.missing) { _ = try QQMusicLiveCacheSnapshot.archivedEntry(databasePath: source.path, songID: "999", temporaryRoot: copies) }
    check(try FileManager.default.contentsOfDirectory(atPath: copies.path).isEmpty, "Temporary files removed after query error")
    stage = "bad WAL refuses stale main value"
    let broken = root.appendingPathComponent("broken")
    try FileManager.default.createDirectory(at: broken, withIntermediateDirectories: false)
    let brokenDB = broken.appendingPathComponent("cache.sqlite")
    let brokenWAL = URL(fileURLWithPath: brokenDB.path + "-wal")
    try before["live.sqlite"]!.write(to: brokenDB)
    let intactWAL = before["live.sqlite-wal"]!
    var badHeader = intactWAL; badHeader[0] ^= 1
    var badFrame = intactWAL; badFrame[badFrame.count - 1] ^= 1
    var oldSalt = intactWAL; oldSalt[32 + 8] ^= 1
    for bad in [badHeader, badFrame, oldSalt, intactWAL.dropLast(), intactWAL.prefix(32)] {
        try Data(bad).write(to: brokenWAL)
        rejects(.invalidWAL) { _ = try QQMusicLiveCacheSnapshot.archivedEntry(databasePath: brokenDB.path, songID: "12345", temporaryRoot: copies) }
        check(try FileManager.default.contentsOfDirectory(atPath: copies.path).isEmpty, "Invalid WAL cleans private copy without stale fallback")
    }
    check(try Data(contentsOf: brokenDB) == before["live.sqlite"]!, "Rejecting damaged WAL leaves test source unchanged")
    stage = "rejections"
    for id in ["", "0", "01", "12345 OR 1=1", UUID().uuidString, "9223372036854775808"] {
        rejects(.invalidSongID) { _ = try QQMusicLiveCacheSnapshot.archivedEntry(databasePath: source.path, songID: id, temporaryRoot: copies) }
    }
    rejects(.invalidPath) { _ = try QQMusicLiveCacheSnapshot.archivedEntry(databasePath: "relative.sqlite", songID: "12345", temporaryRoot: copies) }
    let symlink = sources.appendingPathComponent("link.sqlite")
    try FileManager.default.createSymbolicLink(at: symlink, withDestinationURL: source)
    rejects(.unsafeFile) { _ = try QQMusicLiveCacheSnapshot.archivedEntry(databasePath: symlink.path, songID: "12345", temporaryRoot: copies) }
    try FileManager.default.removeItem(at: symlink)
    let parentLink = root.appendingPathComponent("linked-sources")
    try FileManager.default.createSymbolicLink(at: parentLink, withDestinationURL: sources)
    rejects(.unsafeFile) { _ = try QQMusicLiveCacheSnapshot.archivedEntry(databasePath: parentLink.appendingPathComponent("live.sqlite").path,
                                                                       songID: "12345", temporaryRoot: copies) }
    let journal = URL(fileURLWithPath: source.path + "-journal")
    try Data().write(to: journal)
    rejects(.activeJournal) { _ = try QQMusicLiveCacheSnapshot.archivedEntry(databasePath: source.path, songID: "12345", temporaryRoot: copies) }
    try FileManager.default.removeItem(at: journal)
    rejects(.changed) {
        _ = try QQMusicLiveCacheSnapshot.withDatabase(databasePath: source.path, temporaryRoot: copies) { _ in
            execute(db, "INSERT INTO Cache VALUES('67890.qrc', X'05')")
        }
    }
    check(try FileManager.default.contentsOfDirectory(atPath: copies.path).isEmpty, "Changed source also cleans private copy")
    stage = "ordinary copy"
    let ordinary = sources.appendingPathComponent("ordinary.sqlite")
    var ordinaryDB: OpaquePointer?
    check(sqlite3_open(ordinary.path, &ordinaryDB) == SQLITE_OK, "Open ordinary fixture")
    execute(ordinaryDB!, "CREATE TABLE Cache(keyId TEXT PRIMARY KEY,data BLOB); INSERT INTO Cache VALUES('12345.qrc',X'0908')")
    sqlite3_close(ordinaryDB)
    let ordinaryBefore = try listing(sources)
    check(try QQMusicLiveCacheSnapshot.archivedEntry(databasePath: ordinary.path, songID: "12345", temporaryRoot: copies) == Data([9, 8]),
          "Ordinary non-WAL database works")
    check(try listing(sources) == ordinaryBefore, "Ordinary source and siblings unchanged")
    check(try FileManager.default.contentsOfDirectory(atPath: copies.path).isEmpty, "All successful/error operations leave no private copies")
    stage = "real WAL generation reuse"
    let reusedDirectory = root.appendingPathComponent("reused")
    try FileManager.default.createDirectory(at: reusedDirectory, withIntermediateDirectories: false)
    let reused = reusedDirectory.appendingPathComponent("cache.sqlite")
    var reusedHandle: OpaquePointer?
    check(sqlite3_open(reused.path, &reusedHandle) == SQLITE_OK, "Open test-owned WAL reuse writer")
    let reuseDB = reusedHandle!
    defer { sqlite3_close(reuseDB) }
    execute(reuseDB, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; PRAGMA journal_size_limit=-1; CREATE TABLE Cache(keyId TEXT PRIMARY KEY,data BLOB); CREATE TABLE Padding(id INTEGER PRIMARY KEY,data BLOB); INSERT INTO Cache VALUES('12345.qrc',X'00')")
    check(sqlite3_wal_checkpoint_v2(reuseDB, nil, SQLITE_CHECKPOINT_TRUNCATE, nil, nil) == SQLITE_OK, "Start fixture from empty WAL")
    // Several actual SQLite transactions make the old generation much longer
    // than the next one. Put stale Cache values at its end, after the padding.
    for index in 0..<16 { execute(reuseDB, "INSERT INTO Padding VALUES(\(index),zeroblob(8192))") }
    execute(reuseDB, "BEGIN; UPDATE Cache SET data=X'AA' WHERE keyId='12345.qrc'; INSERT INTO Cache VALUES('99999.qrc',X'BB'); COMMIT")
    let reusedWAL = URL(fileURLWithPath: reused.path + "-wal")
    let oldGeneration = try Data(contentsOf: reusedWAL)
    var logFrames: Int32 = 0, checkpointedFrames: Int32 = 0
    check(sqlite3_wal_checkpoint_v2(reuseDB, nil, SQLITE_CHECKPOINT_RESTART, &logFrames, &checkpointedFrames) == SQLITE_OK &&
          logFrames > 0 && logFrames == checkpointedFrames, "RESTART checkpoints all old frames without truncating")
    execute(reuseDB, "BEGIN; UPDATE Cache SET data=X'CC' WHERE keyId='12345.qrc'; DELETE FROM Cache WHERE keyId='99999.qrc'; COMMIT")
    let newGeneration = try Data(contentsOf: reusedWAL)
    check(newGeneration.count == oldGeneration.count, "SQLite really retained a longer old-generation tail")
    check(newGeneration.subdata(in: 16..<20) != oldGeneration.subdata(in: 16..<20) &&
          newGeneration.subdata(in: 20..<24) != oldGeneration.subdata(in: 20..<24), "Both header salts changed on actual SQLite reset")
    let headerBytes = [UInt8](newGeneration.prefix(32))
    let pageSize = Int(headerBytes[8]) << 24 | Int(headerBytes[9]) << 16 | Int(headerBytes[10]) << 8 | Int(headerBytes[11])
    var firstOldFrame = 32
    while firstOldFrame + 24 <= newGeneration.count &&
        newGeneration.subdata(in: firstOldFrame + 8..<firstOldFrame + 16) == newGeneration.subdata(in: 16..<24) {
        firstOldFrame += pageSize + 24
    }
    check(firstOldFrame > 32 && firstOldFrame < newGeneration.count, "Fixture contains a current-generation prefix followed by old salt")
    check(newGeneration.dropFirst(firstOldFrame) == oldGeneration.dropFirst(firstOldFrame), "Old-salt suffix is byte-for-byte retained from real previous generation")
    let reusedMainOnly = root.appendingPathComponent("reused-main-only.sqlite")
    try Data(contentsOf: reused).write(to: reusedMainOnly)
    check(try QQMusicLiveCacheSnapshot.archivedEntry(databasePath: reusedMainOnly.path, songID: "12345", temporaryRoot: copies) == Data([0xAA]),
          "Reused main file alone still contains the previous generation value")
    let reusedBefore = try listing(reusedDirectory)
    check(try QQMusicLiveCacheSnapshot.archivedEntry(databasePath: reused.path, songID: "12345", temporaryRoot: copies) == Data([0xCC]),
          "Current-generation committed value wins over stale tail")
    rejects(.missing) { _ = try QQMusicLiveCacheSnapshot.archivedEntry(databasePath: reused.path, songID: "99999", temporaryRoot: copies) }
    try QQMusicLiveCacheSnapshot.withDatabase(databasePath: reused.path, temporaryRoot: copies) { _ in
        let folder = try FileManager.default.contentsOfDirectory(at: copies, includingPropertiesForKeys: nil).first!
        let privateWAL = folder.appendingPathComponent("cache.sqlite-wal")
        let privateLength = try FileManager.default.attributesOfItem(atPath: privateWAL.path)[.size] as! NSNumber
        check(privateLength.intValue == firstOldFrame, "Only private WAL is trimmed to verified committed prefix")
    }
    check(try listing(reusedDirectory) == reusedBefore, "Reading reused WAL leaves source DB/WAL/SHM bytes and names unchanged")
    check(try FileManager.default.contentsOfDirectory(atPath: copies.path).isEmpty, "WAL generation trimming cleans private directory")
    print("QQ live-cache copy: \(checks) synthetic checks passed; no player data read")
} catch { fputs("QQ live-cache test failed at \(stage): \(error)\n", stderr); exit(1) }
