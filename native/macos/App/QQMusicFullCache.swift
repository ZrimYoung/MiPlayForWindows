import Foundation
import SQLite3

/// Exact-ID cache access only. The caller must establish the identity from
/// QQ's read-only audio FD and corroborating playback archive before calling.
/// No text search, network lookup, account data or audio decoding is involved.
enum QQMusicFullCache {
    static let maximumLRCBytes = 16 * 1024

    struct Document {
        let document: QQMusicQRCDecoder.Document
        let lyrics: String
        let cacheKind: String
    }

    enum Failure: Error {
        case invalidIdentity, queryFailed, invalidEntry, unavailable, tooLarge
    }

    static func read(databasePath: String, songID: String,
                     durationMilliseconds: Int64) throws -> Document {
        guard QQMusicCacheSnapshot.validSongID(songID),
              (1...QQMusicLyricsProtocol.maxTrackMilliseconds).contains(durationMilliseconds) else {
            throw Failure.invalidIdentity
        }
        return try QQMusicLiveCacheSnapshot.withDatabase(databasePath: databasePath) { database in
            try read(database: database, songID: songID, durationMilliseconds: durationMilliseconds)
        }
    }

    /// Also accepts a caller-owned private SQLite snapshot for deterministic
    /// tests. This overload never opens a path or changes a connection's policy.
    static func read(database: OpaquePointer, songID: String,
                     durationMilliseconds: Int64) throws -> Document {
        guard QQMusicCacheSnapshot.validSongID(songID),
              (1...QQMusicLyricsProtocol.maxTrackMilliseconds).contains(durationMilliseconds) else {
            throw Failure.invalidIdentity
        }
        for kind in ["_ID3.qrc", ".qrc"] {
            guard let archive = try entry(database: database, key: songID + kind) else { continue }
            guard let hex = QQMusicCacheSnapshot.archivedString(archive),
                  let decoded = QQMusicQRCDecoder.decode(hex: hex,
                      duration: Double(durationMilliseconds) / 1000),
                  decoded.lines.contains(where: { $0.words.contains(where: { !$0.text.isEmpty }) }) else {
                // An existing preferred entry with an unreadable payload is
                // not evidence that QQ selected the lower-priority version.
                throw Failure.invalidEntry
            }
            // Select a version before comparing its contents with a live line.
            // A valid higher-priority version must not be silently replaced by
            // another cache variant simply because that variant matches better.
            let lyrics = decoded.lrc
            guard !lyrics.isEmpty, lyrics.utf8.count <= maximumLRCBytes else { throw Failure.tooLarge }
            return Document(document: decoded, lyrics: lyrics, cacheKind: kind)
        }
        throw Failure.unavailable
    }

    /// QQ can prepend an empty-text preroll word. Excluding that word preserves
    /// every real syllable's original timestamp; no timeline shift is inferred.
    static func matches(_ line: QQMusicLyricsLine, document: Document) -> Bool {
        let words = line.words.filter { !$0.text.isEmpty }
        guard !words.isEmpty else { return false }
        return document.document.lines.contains { candidate in
            let cached = candidate.words.filter { !$0.text.isEmpty }
            guard words.count == cached.count else { return false }
            return zip(words, cached).allSatisfy { live, stored in
                live.text.utf8.elementsEqual(stored.text.utf8) &&
                    live.startMilliseconds == Int64(stored.startMilliseconds) &&
                    live.durationMilliseconds == Int64(stored.durationMilliseconds)
            }
        }
    }

    private static func entry(database: OpaquePointer, key: String) throws -> Data? {
        var statement: OpaquePointer?
        guard sqlite3_prepare_v2(database,
            "SELECT data FROM Cache WHERE keyId = ?1 COLLATE BINARY LIMIT 2", -1,
            &statement, nil) == SQLITE_OK, let statement else { throw Failure.queryFailed }
        defer { sqlite3_finalize(statement) }
        let transient = unsafeBitCast(-1, to: sqlite3_destructor_type.self)
        guard sqlite3_bind_text(statement, 1, key, -1, transient) == SQLITE_OK else { throw Failure.queryFailed }
        let first = sqlite3_step(statement)
        if first == SQLITE_DONE { return nil }
        guard first == SQLITE_ROW else { throw Failure.queryFailed }
        let count = Int(sqlite3_column_bytes(statement, 0))
        guard sqlite3_column_type(statement, 0) == SQLITE_BLOB, count > 0,
              count <= QQMusicLiveCacheSnapshot.maximumEntryBytes,
              let bytes = sqlite3_column_blob(statement, 0) else { throw Failure.invalidEntry }
        let data = Data(bytes: bytes, count: count)
        // Duplicate exact keys are ambiguous even if the first one is valid.
        guard sqlite3_step(statement) == SQLITE_DONE else { throw Failure.invalidEntry }
        return data
    }
}
