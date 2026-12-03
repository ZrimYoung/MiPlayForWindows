import Foundation
import SQLite3
import Darwin

/// Bounded reader for an explicitly supplied QQ cache path and exact song ID.
/// Playback identity is validated separately; this type never discovers songs. Source files are opened only
/// with read-only POSIX descriptors; SQLite sees private copies, never the source.
///
/// Accepts only a briefly stable DB/WAL pair. File/path identities, size and both
/// modification/change times are checked before and after copying and querying.
/// This deliberately does not lock the player: metadata checks are not a SQLite
/// reader transaction and do not prove atomicity against an adversarial writer.
/// Source changes and invalid current-generation checksums fail closed. The
/// conservative WAL salt-boundary behavior and its limits are documented below;
/// callers must not retry indefinitely.
enum QQMusicLiveCacheSnapshot {
    static let maximumDatabaseBytes: Int64 = 1024 * 1024 * 1024
    static let maximumWALBytes: Int64 = 256 * 1024 * 1024
    static let maximumEntryBytes = 1024 * 1024

    enum Failure: String, Error {
        case invalidPath = "invalid_database_path"
        case invalidSongID = "invalid_song_id"
        case inaccessible = "cache_inaccessible"
        case unsafeFile = "cache_not_regular_or_contains_symlink"
        case tooLarge = "cache_size_limit"
        case invalidDatabase = "invalid_database"
        case invalidWAL = "wal_not_complete_for_snapshot"
        case activeJournal = "cache_has_rollback_journal"
        case changed = "cache_changed_during_copy_or_read"
        case temporaryCopyFailed = "temporary_cache_copy_failed"
        case queryFailed = "cache_query_failed"
        case missing = "exact_qrc_key_not_found"
        case invalidEntry = "invalid_cache_entry"
    }

    static func archivedEntry(databasePath: String, songID: String,
                              temporaryRoot: URL = FileManager.default.temporaryDirectory) throws -> Data {
        guard (1...19).contains(songID.utf8.count), songID.utf8.first != 48,
              songID.utf8.allSatisfy({ (48...57).contains($0) }),
              let integer = Int64(songID), integer > 0 else { throw Failure.invalidSongID }
        return try withDatabase(databasePath: databasePath, temporaryRoot: temporaryRoot) { db in
            var statement: OpaquePointer?
            guard sqlite3_prepare_v2(db, "SELECT data FROM Cache WHERE keyId = ?1 COLLATE BINARY LIMIT 2", -1,
                                     &statement, nil) == SQLITE_OK else { throw Failure.queryFailed }
            defer { sqlite3_finalize(statement) }
            let transient = unsafeBitCast(-1, to: sqlite3_destructor_type.self)
            guard sqlite3_bind_text(statement, 1, songID + ".qrc", -1, transient) == SQLITE_OK else { throw Failure.queryFailed }
            let first = sqlite3_step(statement)
            if first == SQLITE_DONE { throw Failure.missing }
            guard first == SQLITE_ROW else { throw Failure.queryFailed }
            let length = Int(sqlite3_column_bytes(statement, 0))
            guard sqlite3_column_type(statement, 0) == SQLITE_BLOB, length > 0, length <= maximumEntryBytes,
                  let bytes = sqlite3_column_blob(statement, 0) else { throw Failure.invalidEntry }
            let result = Data(bytes: bytes, count: length)
            guard sqlite3_step(statement) == SQLITE_DONE else { throw Failure.invalidEntry }
            return result
        }
    }

    /// The synchronous closure can inspect this private copy only. Do not retain
    /// its SQLite handle or statements. The copy is deleted on success or error.
    static func withDatabase<T>(databasePath: String,
                                temporaryRoot: URL = FileManager.default.temporaryDirectory,
                                _ read: (OpaquePointer) throws -> T) throws -> T {
        guard databasePath.hasPrefix("/"), !databasePath.contains("\0") else { throw Failure.invalidPath }
        let components = databasePath.split(separator: "/", omittingEmptySubsequences: false)
        guard components.count >= 2, !components.dropFirst().contains(where: { $0.isEmpty || $0 == "." || $0 == ".." }),
              let last = components.last, !last.isEmpty else { throw Failure.invalidPath }
        let name = String(last)
        let parentPath = "/" + components.dropFirst().dropLast().joined(separator: "/")
        let parent = try openDirectoryWithoutSymlinks(parentPath)
        defer { close(parent) }
        let parentIdentity = try identity(parent)
        try rejectJournal(parent, name)
        let database = try openSource(parent: parent, name: name, optional: false)!
        defer { close(database.descriptor) }
        let wal = try openSource(parent: parent, name: name + "-wal", optional: true)
        defer { if let wal { close(wal.descriptor) } }
        guard database.identity.size >= 100 else { throw Failure.invalidDatabase }
        guard database.identity.size <= maximumDatabaseBytes,
              (wal?.identity.size ?? 0) <= maximumWALBytes else { throw Failure.tooLarge }
        var header = [UInt8](repeating: 0, count: 16)
        guard pread(database.descriptor, &header, header.count, 0) == 16,
              header == Array("SQLite format 3\0".utf8) else { throw Failure.invalidDatabase }
        try validateSources(parent: parent, parentPath: parentPath, parentIdentity: parentIdentity,
                            name: name, database: database, wal: wal)

        let folder = try makeTemporaryDirectory(root: temporaryRoot)
        defer { try? FileManager.default.removeItem(at: folder) }
        let copy = folder.appendingPathComponent("cache.sqlite")
        try copyFile(database, to: copy)
        if let wal {
            let copyWAL = URL(fileURLWithPath: copy.path + "-wal")
            try copyFile(wal, to: copyWAL)
            try validateAndTrimWAL(copyWAL, database: copy, length: wal.identity.size)
        }
        try validateSources(parent: parent, parentPath: parentPath, parentIdentity: parentIdentity,
                            name: name, database: database, wal: wal)

        // Read/write is intentional only for the private copy: SQLite can build
        // its own SHM and recover the copied WAL. immutable=1 would ignore WAL.
        var db: OpaquePointer?
        let opened = sqlite3_open_v2(copy.path, &db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_NOMUTEX | SQLITE_OPEN_PRIVATECACHE, nil)
        defer { if let db { sqlite3_close(db) } }
        guard opened == SQLITE_OK, let db else { throw Failure.invalidDatabase }
        sqlite3_busy_timeout(db, 50)
        sqlite3_limit(db, SQLITE_LIMIT_LENGTH, Int32(maximumEntryBytes + 8192))
        sqlite3_limit(db, SQLITE_LIMIT_SQL_LENGTH, 4096)
        sqlite3_limit(db, SQLITE_LIMIT_EXPR_DEPTH, 32)
        guard sqlite3_exec(db, "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY", nil, nil, nil) == SQLITE_OK else {
            throw Failure.invalidDatabase
        }
        let deadline = Deadline()
        sqlite3_progress_handler(db, 1000, { context in
            guard let context else { return 1 }
            return ProcessInfo.processInfo.systemUptime >= Unmanaged<Deadline>.fromOpaque(context).takeUnretainedValue().end ? 1 : 0
        }, Unmanaged.passUnretained(deadline).toOpaque())
        defer { sqlite3_progress_handler(db, 0, nil, nil); withExtendedLifetime(deadline) {} }
        let result = try read(db)
        try validateSources(parent: parent, parentPath: parentPath, parentIdentity: parentIdentity,
                            name: name, database: database, wal: wal)
        return result
    }

    private final class Deadline { let end = ProcessInfo.processInfo.systemUptime + 2 }
    private struct Identity: Equatable {
        let device: Int32
        let inode: UInt64
        let size: Int64
        let modifiedSeconds: Int
        let modifiedNanoseconds: Int
        let changedSeconds: Int
        let changedNanoseconds: Int
        init(_ value: stat) {
            device = value.st_dev; inode = value.st_ino; size = value.st_size
            modifiedSeconds = value.st_mtimespec.tv_sec; modifiedNanoseconds = value.st_mtimespec.tv_nsec
            changedSeconds = value.st_ctimespec.tv_sec; changedNanoseconds = value.st_ctimespec.tv_nsec
        }
    }
    private struct Source { let descriptor: Int32; let identity: Identity }
    private static func identity(_ descriptor: Int32) throws -> Identity {
        var value = stat()
        guard fstat(descriptor, &value) == 0 else { throw Failure.inaccessible }
        return Identity(value)
    }
    private static func openDirectoryWithoutSymlinks(_ path: String) throws -> Int32 {
        var descriptor = open("/", O_RDONLY | O_DIRECTORY | O_CLOEXEC)
        guard descriptor >= 0 else { throw Failure.inaccessible }
        do {
            for component in path.split(separator: "/") {
                let next = openat(descriptor, String(component), O_RDONLY | O_DIRECTORY | O_CLOEXEC | O_NOFOLLOW)
                guard next >= 0 else { throw errno == ELOOP || errno == ENOTDIR ? Failure.unsafeFile : Failure.inaccessible }
                close(descriptor); descriptor = next
            }
            return descriptor
        } catch { close(descriptor); throw error }
    }
    private static func openSource(parent: Int32, name: String, optional: Bool) throws -> Source? {
        let descriptor = openat(parent, name, O_RDONLY | O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK)
        if descriptor < 0 {
            if optional && errno == ENOENT { return nil }
            throw errno == ELOOP ? Failure.unsafeFile : Failure.inaccessible
        }
        var value = stat()
        guard fstat(descriptor, &value) == 0 else { close(descriptor); throw Failure.inaccessible }
        guard (value.st_mode & S_IFMT) == S_IFREG else { close(descriptor); throw Failure.unsafeFile }
        return Source(descriptor: descriptor, identity: Identity(value))
    }
    private static func entryIdentity(_ parent: Int32, _ name: String) throws -> Identity? {
        var value = stat()
        guard fstatat(parent, name, &value, AT_SYMLINK_NOFOLLOW) == 0 else {
            if errno == ENOENT { return nil }; throw Failure.inaccessible
        }
        guard (value.st_mode & S_IFMT) == S_IFREG else { throw Failure.unsafeFile }
        return Identity(value)
    }
    private static func rejectJournal(_ parent: Int32, _ name: String) throws {
        var value = stat()
        if fstatat(parent, name + "-journal", &value, AT_SYMLINK_NOFOLLOW) == 0 { throw Failure.activeJournal }
        guard errno == ENOENT else { throw Failure.inaccessible }
    }
    private static func validateSources(parent: Int32, parentPath: String, parentIdentity: Identity,
                                         name: String, database: Source, wal: Source?) throws {
        try rejectJournal(parent, name)
        guard try identity(database.descriptor) == database.identity,
              try entryIdentity(parent, name) == database.identity,
              try entryIdentity(parent, name + "-wal") == wal?.identity else { throw Failure.changed }
        if let wal, try identity(wal.descriptor) != wal.identity { throw Failure.changed }
        let current = try openDirectoryWithoutSymlinks(parentPath)
        defer { close(current) }
        let currentIdentity = try identity(current)
        // Directory timestamps may change when unrelated cache entries change;
        // only its device/inode must still identify the anchored parent.
        guard currentIdentity.device == parentIdentity.device, currentIdentity.inode == parentIdentity.inode else { throw Failure.changed }
    }
    private static func makeTemporaryDirectory(root: URL) throws -> URL {
        guard root.isFileURL else { throw Failure.temporaryCopyFailed }
        let resolved = root.standardizedFileURL.resolvingSymlinksInPath()
        var template = Array(resolved.appendingPathComponent("miplay-qq-cache-XXXXXX").path.utf8CString)
        guard mkdtemp(&template) != nil else { throw Failure.temporaryCopyFailed }
        let folder = URL(fileURLWithPath: String(cString: template), isDirectory: true)
        guard chmod(folder.path, 0o700) == 0 else {
            try? FileManager.default.removeItem(at: folder); throw Failure.temporaryCopyFailed
        }
        return folder
    }
    private static func copyFile(_ source: Source, to destination: URL) throws {
        let output = open(destination.path, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0o600)
        guard output >= 0 else { throw Failure.temporaryCopyFailed }
        defer { close(output) }
        var offset: Int64 = 0
        var buffer = [UInt8](repeating: 0, count: 64 * 1024)
        while offset < source.identity.size {
            let request = min(buffer.count, Int(source.identity.size - offset))
            let count = pread(source.descriptor, &buffer, request, off_t(offset))
            if count < 0 && errno == EINTR { continue }
            guard count > 0 else { throw Failure.changed }
            var written = 0
            while written < count {
                let next = buffer.withUnsafeBytes { write(output, $0.baseAddress!.advanced(by: written), count - written) }
                if next < 0 && errno == EINTR { continue }
                guard next > 0 else { throw Failure.temporaryCopyFailed }
                written += next
            }
            offset += Int64(count)
        }
    }

    /// SQLite can quietly ignore a bad WAL and return older main-DB data. This
    /// probe accepts only a continuous checksum-valid committed prefix for the
    /// current header. A WAL reset may leave older-generation frames at the end;
    /// stop on a salt change and trim ONLY the private copy to its last commit.
    /// Both salts must change, and there must be no uncommitted same-salt prefix
    /// after that commit. Partial frames and same-salt checksum errors fail closed.
    /// Salt mismatch alone cannot prove a tail's origin: it might also be damaged
    /// metadata, so this does not promise detection of every corrupted WAL.
    /// Format: https://sqlite.org/fileformat2.html#wal_file_format
    private static func validateAndTrimWAL(_ wal: URL, database: URL, length: Int64) throws {
        guard length >= 32 else { throw Failure.invalidWAL }
        let descriptor = open(wal.path, O_RDONLY | O_CLOEXEC | O_NOFOLLOW)
        guard descriptor >= 0 else { throw Failure.temporaryCopyFailed }
        defer { close(descriptor) }
        let header = try readBlock(descriptor, length: 32, offset: 0)
        let magic = word(header, 0)
        guard magic == 0x377f0682 || magic == 0x377f0683,
              word(header, 4) == 3_007_000 else { throw Failure.invalidWAL }
        let pageSize = Int(word(header, 8))
        guard pageSize >= 512, pageSize <= 65536, pageSize & (pageSize - 1) == 0,
              (length - 32) % Int64(pageSize + 24) == 0 else { throw Failure.invalidWAL }
        let main = open(database.path, O_RDONLY | O_CLOEXEC | O_NOFOLLOW)
        guard main >= 0 else { throw Failure.temporaryCopyFailed }
        defer { close(main) }
        let mainHeader = try readBlock(main, length: 18, offset: 0)
        let encodedPageSize = Int(mainHeader[16]) * 256 + Int(mainHeader[17])
        guard (encodedPageSize == 1 ? 65536 : encodedPageSize) == pageSize else { throw Failure.invalidWAL }
        let bigEndian = magic == 0x377f0683
        var checksum: (UInt32, UInt32) = (0, 0)
        updateChecksum(Array(header.prefix(24)), bigEndian: bigEndian, value: &checksum)
        guard checksum.0 == word(header, 24), checksum.1 == word(header, 28) else { throw Failure.invalidWAL }
        var offset: Int64 = 32
        var lastCommit: Int64?
        while offset < length {
            let frame = try readBlock(descriptor, length: pageSize + 24, offset: offset)
            guard word(frame, 0) > 0, word(frame, 0) != UInt32.max else { throw Failure.invalidWAL }
            let firstSaltMatches = word(frame, 8) == word(header, 16)
            let secondSaltMatches = word(frame, 12) == word(header, 20)
            if !firstSaltMatches || !secondSaltMatches {
                // Never search later frames for a matching salt. A one-field
                // mismatch is refused rather than classified as a generation.
                guard !firstSaltMatches, !secondSaltMatches, lastCommit == offset else { throw Failure.invalidWAL }
                break
            }
            updateChecksum(Array(frame.prefix(8)), bigEndian: bigEndian, value: &checksum)
            updateChecksum(Array(frame.dropFirst(24)), bigEndian: bigEndian, value: &checksum)
            guard checksum.0 == word(frame, 16), checksum.1 == word(frame, 20) else { throw Failure.invalidWAL }
            offset += Int64(frame.count)
            if word(frame, 4) != 0 { lastCommit = offset }
        }
        guard let lastCommit, lastCommit == offset else { throw Failure.invalidWAL }
        if lastCommit < length {
            // This path was created inside our 0700 directory, never a source
            // path. SQLite must not scan any ignored tail in the private copy.
            let output = open(wal.path, O_WRONLY | O_CLOEXEC | O_NOFOLLOW)
            guard output >= 0 else { throw Failure.temporaryCopyFailed }
            defer { close(output) }
            guard ftruncate(output, off_t(lastCommit)) == 0 else { throw Failure.temporaryCopyFailed }
        }
    }
    private static func readBlock(_ descriptor: Int32, length: Int, offset: Int64) throws -> [UInt8] {
        var bytes = [UInt8](repeating: 0, count: length)
        var position = 0
        while position < length {
            let count = bytes.withUnsafeMutableBytes { pread(descriptor, $0.baseAddress!.advanced(by: position), length - position, off_t(offset + Int64(position))) }
            if count < 0 && errno == EINTR { continue }
            guard count > 0 else { throw Failure.invalidWAL }
            position += count
        }
        return bytes
    }
    private static func word(_ bytes: [UInt8], _ offset: Int, bigEndian: Bool = true) -> UInt32 {
        if bigEndian { return UInt32(bytes[offset]) << 24 | UInt32(bytes[offset + 1]) << 16 | UInt32(bytes[offset + 2]) << 8 | UInt32(bytes[offset + 3]) }
        return UInt32(bytes[offset + 3]) << 24 | UInt32(bytes[offset + 2]) << 16 | UInt32(bytes[offset + 1]) << 8 | UInt32(bytes[offset])
    }
    private static func updateChecksum(_ bytes: [UInt8], bigEndian: Bool, value: inout (UInt32, UInt32)) {
        for offset in stride(from: 0, to: bytes.count, by: 8) {
            value.0 = value.0 &+ word(bytes, offset, bigEndian: bigEndian) &+ value.1
            value.1 = value.1 &+ word(bytes, offset + 4, bigEndian: bigEndian) &+ value.0
        }
    }
}
