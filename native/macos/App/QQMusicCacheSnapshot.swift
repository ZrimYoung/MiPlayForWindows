import Foundation
import SQLite3
import Darwin

/// An explicitly supplied, stable database snapshot only. This prototype never
/// discovers QQ's private paths, opens a writable connection or guesses a song.
enum QQMusicCacheSnapshot {
    static let maxArchiveBytes = 1024 * 1024
    static let maxDatabaseBytes: Int64 = 1024 * 1024 * 1024

    enum Failure: String, Error {
        case invalidSongID = "invalid_song_id"
        case invalidDuration = "invalid_duration"
        case invalidPath = "invalid_database_path"
        case inaccessible = "snapshot_inaccessible"
        case activeSidecars = "snapshot_has_journal_or_sidecars"
        case invalidDatabase = "invalid_database"
        case changed = "snapshot_changed_during_read"
        case queryFailed = "cache_query_failed"
        case missing = "exact_qrc_key_not_found"
        case invalidEntry = "invalid_cache_entry"
        case invalidArchive = "unsupported_string_archive"
        case invalidQRC = "invalid_or_unsupported_qrc"
    }

    static func validSongID(_ value: String) -> Bool {
        guard (1...19).contains(value.utf8.count), value.utf8.first != 48,
              value.utf8.allSatisfy({ (48...57).contains($0) }),
              let integer = Int64(value), integer > 0 else { return false }
        return true
    }

    static func read(database: URL, songID: String, duration: Double) throws -> QQMusicQRCDecoder.Document {
        guard duration.isFinite, duration > 0, duration <= 86400 else { throw Failure.invalidDuration }
        let blob = try archivedEntry(database: database, songID: songID)
        guard let hex = archivedString(blob) else { throw Failure.invalidArchive }
        guard let document = QQMusicQRCDecoder.decode(hex: hex, duration: duration) else { throw Failure.invalidQRC }
        return document
    }

    static func archivedEntry(database: URL, songID: String) throws -> Data {
        guard validSongID(songID) else { throw Failure.invalidSongID }
        guard database.isFileURL, (database.path as NSString).isAbsolutePath else { throw Failure.invalidPath }
        let file = database.standardizedFileURL.resolvingSymlinksInPath()
        try rejectSidecars(file)
        let before = try fingerprint(file)
        guard before.size >= 100, before.size <= maxDatabaseBytes else { throw Failure.invalidDatabase }
        guard let handle = try? FileHandle(forReadingFrom: file) else { throw Failure.inaccessible }
        let header = try? handle.read(upToCount: 16)
        try? handle.close()
        guard header == Data("SQLite format 3\0".utf8) else { throw Failure.invalidDatabase }

        // immutable prevents SQLite from creating WAL/SHM files. It is safe here
        // only for a stable snapshot without sidecars, never a live WAL cache.
        var components = URLComponents(url: file, resolvingAgainstBaseURL: false)!
        components.queryItems = [URLQueryItem(name: "mode", value: "ro"), URLQueryItem(name: "immutable", value: "1")]
        guard let uri = components.string else { throw Failure.invalidPath }
        var db: OpaquePointer?
        let opened = sqlite3_open_v2(uri, &db, SQLITE_OPEN_READONLY | SQLITE_OPEN_URI | SQLITE_OPEN_NOMUTEX, nil)
        defer { if let db { sqlite3_close(db) } }
        guard opened == SQLITE_OK, let db, sqlite3_db_readonly(db, "main") == 1 else { throw Failure.inaccessible }
        sqlite3_busy_timeout(db, 50)
        sqlite3_limit(db, SQLITE_LIMIT_LENGTH, Int32(maxArchiveBytes + 8192))
        sqlite3_limit(db, SQLITE_LIMIT_SQL_LENGTH, 4096)
        sqlite3_limit(db, SQLITE_LIMIT_EXPR_DEPTH, 32)
        let deadline = Deadline()
        sqlite3_progress_handler(db, 1000, { context in
            guard let context else { return 1 }
            let deadline = Unmanaged<Deadline>.fromOpaque(context).takeUnretainedValue()
            return ProcessInfo.processInfo.systemUptime >= deadline.expiration ? 1 : 0
        }, Unmanaged.passUnretained(deadline).toOpaque())
        defer { sqlite3_progress_handler(db, 0, nil, nil); withExtendedLifetime(deadline) {} }

        var statement: OpaquePointer?
        let sql = "SELECT data FROM Cache WHERE keyId = ?1 COLLATE BINARY LIMIT 2"
        guard sqlite3_prepare_v2(db, sql, -1, &statement, nil) == SQLITE_OK else { throw Failure.queryFailed }
        defer { sqlite3_finalize(statement) }
        let key = songID + ".qrc"
        let transient = unsafeBitCast(-1, to: sqlite3_destructor_type.self)
        guard sqlite3_bind_text(statement, 1, key, -1, transient) == SQLITE_OK else { throw Failure.queryFailed }
        let first = sqlite3_step(statement)
        if first == SQLITE_DONE { throw Failure.missing }
        guard first == SQLITE_ROW else { throw Failure.queryFailed }
        let count = Int(sqlite3_column_bytes(statement, 0))
        guard sqlite3_column_type(statement, 0) == SQLITE_BLOB, count > 0, count <= maxArchiveBytes,
              let pointer = sqlite3_column_blob(statement, 0) else { throw Failure.invalidEntry }
        let data = Data(bytes: pointer, count: count)
        // Do not accept ambiguous keys in a changed or unexpected schema.
        guard sqlite3_step(statement) == SQLITE_DONE else { throw Failure.invalidEntry }
        try rejectSidecars(file)
        guard try fingerprint(file) == before else { throw Failure.changed }
        return data
    }

    /// Inspect the property-list graph, never instantiate archived classes. Only
    /// the observed minimal NSKeyedArchiver root-string shape is supported.
    static func archivedString(_ data: Data) -> String? {
        guard !data.isEmpty, data.count <= maxArchiveBytes,
              data.starts(with: Data("bplist00".utf8)),
              let archive = (try? PropertyListSerialization.propertyList(from: data, format: nil)) as? [String: Any],
              archive.count == 4, archive["$archiver"] as? String == "NSKeyedArchiver",
              (archive["$version"] as? NSNumber)?.intValue == 100000,
              let objects = archive["$objects"] as? [Any], objects.count == 2,
              objects[0] as? String == "$null", let value = objects[1] as? String,
              !value.isEmpty, value.utf8.count <= maxArchiveBytes,
              let top = archive["$top"] as? [String: Any], top.count == 1, let root = top["root"],
              !(root is NSDictionary),
              let xml = try? PropertyListSerialization.data(fromPropertyList: ["root": root], format: .xml, options: 0),
              xml.count < 4096, let text = String(data: xml, encoding: .utf8) else { return nil }
        // Foundation represents binary-plist UID references as opaque CF values.
        // Its XML serialization exposes the reference without a private API.
        // Match the whole generated graph, rather than searching arbitrary text.
        let shape = #"(?s)\A<\?xml[^>]*\?>\s*<!DOCTYPE plist[^>]*>\s*<plist version="1.0">\s*<dict>\s*<key>root</key>\s*<dict>\s*<key>CF\$UID</key>\s*<integer>1</integer>\s*</dict>\s*</dict>\s*</plist>\s*\z"#
        guard text.range(of: shape, options: .regularExpression) != nil else { return nil }
        return value.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private final class Deadline {
        let expiration = ProcessInfo.processInfo.systemUptime + 2
    }
    private struct Fingerprint: Equatable {
        let device: Int32
        let inode: UInt64
        let size: Int64
        let modifiedSeconds: Int
        let modifiedNanoseconds: Int
    }
    private static func fingerprint(_ file: URL) throws -> Fingerprint {
        var info = stat()
        guard lstat(file.path, &info) == 0 else { throw Failure.inaccessible }
        guard (info.st_mode & S_IFMT) == S_IFREG else { throw Failure.invalidDatabase }
        return Fingerprint(device: info.st_dev, inode: info.st_ino, size: info.st_size,
                           modifiedSeconds: info.st_mtimespec.tv_sec, modifiedNanoseconds: info.st_mtimespec.tv_nsec)
    }
    private static func rejectSidecars(_ file: URL) throws {
        for suffix in ["-wal", "-shm", "-journal"] {
            var info = stat()
            if lstat(file.path + suffix, &info) == 0 { throw Failure.activeSidecars }
            guard errno == ENOENT else { throw Failure.inaccessible }
        }
    }
}
