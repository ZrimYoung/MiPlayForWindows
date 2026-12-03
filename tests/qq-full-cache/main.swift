import Foundation
import SQLite3
import zlib
import Darwin

// Test-owned in-memory/file databases and synthetic lyrics only. This executable
// never discovers QQ Music, opens its cache, or sends player/network commands.
var checks = 0
func check(_ condition: Bool, _ message: String) {
    checks += 1
    guard condition else { fputs("FAIL: \(message)\n", stderr); exit(1) }
}
func rejected(_ message: String, _ operation: () throws -> Void) {
    do { try operation(); check(false, message) }
    catch { check(true, message) }
}
func rejectedAsTooLarge(_ message: String, _ operation: () throws -> Void) {
    do { try operation(); check(false, message) }
    catch QQMusicFullCache.Failure.tooLarge { check(true, message) }
    catch { check(false, "Expected tooLarge: \(message), got \(error)") }
}
func archived(_ value: Any) throws -> Data {
    try NSKeyedArchiver.archivedData(withRootObject: value, requiringSecureCoding: true)
}
func createCache(_ database: OpaquePointer, entries: [(String, Data)]) throws {
    guard sqlite3_exec(database, "CREATE TABLE Cache(keyId TEXT COLLATE NOCASE, data BLOB)", nil, nil, nil) == SQLITE_OK else {
        throw TestFailure.fixture
    }
    var statement: OpaquePointer?
    guard sqlite3_prepare_v2(database, "INSERT INTO Cache VALUES(?1,?2)", -1, &statement, nil) == SQLITE_OK else {
        throw TestFailure.fixture
    }
    defer { sqlite3_finalize(statement) }
    let transient = unsafeBitCast(-1, to: sqlite3_destructor_type.self)
    for (key, value) in entries {
        sqlite3_reset(statement); sqlite3_clear_bindings(statement)
        guard sqlite3_bind_text(statement, 1, key, -1, transient) == SQLITE_OK,
              value.withUnsafeBytes({ sqlite3_bind_blob(statement, 2, $0.baseAddress, Int32(value.count), transient) }) == SQLITE_OK,
              sqlite3_step(statement) == SQLITE_DONE else { throw TestFailure.fixture }
    }
}
func withCache<T>(_ entries: [(String, Data)], _ operation: (OpaquePointer) throws -> T) throws -> T {
    var database: OpaquePointer?
    guard sqlite3_open(":memory:", &database) == SQLITE_OK, let database else { throw TestFailure.fixture }
    defer { sqlite3_close(database) }
    try createCache(database, entries: entries)
    return try operation(database)
}
func read(_ entries: [(String, Data)], songID: String = "12345", duration: Int64 = 10_000) throws -> QQMusicFullCache.Document {
    try withCache(entries) { try QQMusicFullCache.read(database: $0, songID: songID, durationMilliseconds: duration) }
}
func live(_ line: QQMusicQRCDecoder.Line) -> QQMusicLyricsLine {
    QQMusicLyricsLine(text: line.text, words: line.words.map {
        QQMusicLyricsWord(text: $0.text, startMilliseconds: Int64($0.startMilliseconds),
                          durationMilliseconds: Int64($0.durationMilliseconds))
    })
}
func replacing(_ line: QQMusicLyricsLine, index: Int, word: QQMusicLyricsWord) -> QQMusicLyricsLine {
    var words = line.words; words[index] = word
    return QQMusicLyricsLine(text: line.text, words: words)
}
enum TestFailure: Error { case fixture }

// The independently generated fixture verifies the decoder elsewhere. Additional
// payloads below vary only selection/size semantics, using the already-tested
// codec to package test-owned text as QQ's archived QRC representation.
func xml(_ content: String) -> String {
    let attribute = content.replacingOccurrences(of: "&", with: "&amp;")
        .replacingOccurrences(of: "\"", with: "&quot;")
        .replacingOccurrences(of: "<", with: "&lt;")
        .replacingOccurrences(of: ">", with: "&gt;")
        .replacingOccurrences(of: "\n", with: "&#10;")
    return "<Lyric_1 LyricType=\"1\" LyricContent=\"" + attribute + "\"/>"
}
func ciphertext(_ content: String) throws -> String {
    let bytes = Array(xml(content).utf8)
    var count = compressBound(uLong(bytes.count))
    var compressed = [UInt8](repeating: 0, count: Int(count))
    let result = bytes.withUnsafeBufferPointer { source in
        compressed.withUnsafeMutableBufferPointer { target in
            compress2(target.baseAddress!, &count, source.baseAddress!, uLong(source.count), Z_BEST_SPEED)
        }
    }
    guard result == Z_OK else { throw TestFailure.fixture }
    compressed = Array(compressed.prefix(Int(count)))
    compressed += [UInt8](repeating: 0, count: (8 - compressed.count % 8) % 8)
    for (key, encrypt) in [("!@#)(*$%", true), ("123ZXC!@", false), ("!@#)(NHL", true)] {
        guard let value = QQMusicDES.transform(compressed, key: Array(key.utf8), encrypt: encrypt) else { throw TestFailure.fixture }
        compressed = value
    }
    return compressed.map { String(format: "%02x", $0) }.joined()
}

do {
    let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: URL(fileURLWithPath: CommandLine.arguments[1]))) as! [String: Any]
    let hex = fixture["hex"] as! String
    let blob = try archived(hex)
    let expectedLyrics = fixture["expectedLRC"] as! String
    let ordinary = try read([("12345.qrc", blob), ("99999.qrc", Data("invalid other song".utf8))])
    check(ordinary.cacheKind == ".qrc", "standard cache kind")
    check(ordinary.lyrics == expectedLyrics && ordinary.document.lines.count == 2,
          "exact requested ID returns the full independent fixture")
    let exactLine = live(ordinary.document.lines[0])
    check(QQMusicFullCache.matches(exactLine, document: ordinary), "all live word triples match exact cache version")

    rejected("missing requested ID must not search other songs") {
        _ = try read([("99999.qrc", blob)])
    }
    rejected("invalid requested payload must not use another song's valid lyrics") {
        _ = try read([("12345.qrc", Data("invalid".utf8)), ("99999.qrc", blob)])
    }
    rejected("case-insensitive table collation must not broaden exact cache key") {
        _ = try read([("12345.QRC", blob)])
    }
    for id in ["", "0", "012345", "12345 OR 1=1", "12345.qrc", "../12345"] {
        rejected("noncanonical song identity rejected") { _ = try read([("12345.qrc", blob)], songID: id) }
    }

    let alternateText = "[1000,2000]Preferred(1000,2000)\n[4000,1000]Version(4000,1000)"
    let preferredBlob = try archived(ciphertext(alternateText))
    let preferred = try read([("12345.qrc", blob), ("12345_ID3.qrc", preferredBlob)])
    check(preferred.cacheKind == "_ID3.qrc" && preferred.lyrics == "[00:01.00]Preferred\n[00:04.00]Version",
          "ID3 QRC is selected before standard QRC")
    check(QQMusicFullCache.matches(live(preferred.document.lines[0]), document: preferred), "preferred version matches itself")
    check(!QQMusicFullCache.matches(exactLine, document: preferred),
          "live mismatch cannot secretly choose the lower-priority standard version")
    rejected("corrupt highest-priority entry must not fall back to lower-priority valid QRC") {
        _ = try read([("12345_ID3.qrc", Data("invalid".utf8)), ("12345.qrc", blob)])
    }
    rejected("duplicate highest-priority entries are ambiguous even if standard version exists") {
        _ = try read([("12345_ID3.qrc", preferredBlob), ("12345_ID3.qrc", preferredBlob), ("12345.qrc", blob)])
    }
    rejected("a nonstring archive at highest priority cannot be searched for an embedded lyric") {
        _ = try read([("12345_ID3.qrc", try archived([hex])), ("12345.qrc", blob)])
    }

    let emptyPreroll = QQMusicLyricsWord(text: "", startMilliseconds: 400, durationMilliseconds: 600)
    check(!QQMusicFullCache.matches(QQMusicLyricsLine(text: exactLine.text, words: []), document: ordinary) &&
          !QQMusicFullCache.matches(QQMusicLyricsLine(text: exactLine.text, words: [emptyPreroll]), document: ordinary),
          "display text or empty preroll alone cannot establish lyric identity")
    check(QQMusicFullCache.matches(QQMusicLyricsLine(text: exactLine.text, words: [emptyPreroll] + exactLine.words), document: ordinary),
          "QQ's empty-text preroll word does not change real lyric identity")
    check(!QQMusicFullCache.matches(QQMusicLyricsLine(text: exactLine.text, words: exactLine.words + [exactLine.words[0]]), document: ordinary),
          "an extra nonempty word cannot be filtered as preroll")
    for text in [" ", "\u{200b}"] {
        let fakePreroll = QQMusicLyricsWord(text: text, startMilliseconds: 400, durationMilliseconds: 600)
        check(!QQMusicFullCache.matches(QQMusicLyricsLine(text: exactLine.text, words: [fakePreroll] + exactLine.words), document: ordinary),
              "only empty text may be filtered; whitespace and invisible text remain meaningful")
    }
    check(QQMusicFullCache.matches(QQMusicLyricsLine(text: "QQ display formatting may differ", words: exactLine.words), document: ordinary),
          "display line formatting does not override exact real word identity")
    check(!QQMusicFullCache.matches(QQMusicLyricsLine(text: exactLine.text, words: Array(exactLine.words.dropLast())), document: ordinary),
          "missing real word rejected")
    let first = exactLine.words[0]
    for fake in [
        QQMusicLyricsWord(text: first.text + "x", startMilliseconds: first.startMilliseconds, durationMilliseconds: first.durationMilliseconds),
        QQMusicLyricsWord(text: first.text, startMilliseconds: first.startMilliseconds + 1, durationMilliseconds: first.durationMilliseconds),
        QQMusicLyricsWord(text: first.text, startMilliseconds: first.startMilliseconds, durationMilliseconds: first.durationMilliseconds + 1)
    ] {
        check(!QQMusicFullCache.matches(replacing(exactLine, index: 0, word: fake), document: ordinary),
              "real word text, start and duration each require exact equality")
    }

    let accentedWord = QQMusicQRCDecoder.Word(startMilliseconds: 1000, durationMilliseconds: 500, text: "\u{00e9}")
    let accentedDocument = QQMusicQRCDecoder.Document(lines: [.init(startMilliseconds: 1000, durationMilliseconds: 500, words: [accentedWord])])
    let accented = QQMusicFullCache.Document(document: accentedDocument, lyrics: accentedDocument.lrc, cacheKind: ".qrc")
    let accentedLine = live(accentedDocument.lines[0])
    check(QQMusicFullCache.matches(accentedLine, document: accented), "exact UTF-8 baseline")
    check(QQMusicFullCache.matches(QQMusicLyricsLine(text: "e\u{0301}", words: accentedLine.words), document: accented),
          "display line normalization does not change exact underlying real words")
    let decomposedWord = QQMusicLyricsWord(text: "e\u{0301}", startMilliseconds: 1000, durationMilliseconds: 500)
    check(!QQMusicFullCache.matches(replacing(accentedLine, index: 0, word: decomposedWord), document: accented),
          "canonically equivalent word strings with different UTF-8 are not identical")

    let offsetDocument = QQMusicQRCDecoder.parseXML(Data(xml("[offset:250]\n[1000,2000]Hel(1000,500)lo (1500,500)世界(2000,1000)\n[4000,1000]Sec(4000,500)ond(4500,500)").utf8), duration: 10)!
    let shifted = QQMusicFullCache.Document(document: offsetDocument, lyrics: offsetDocument.lrc, cacheKind: ".qrc")
    check(!QQMusicFullCache.matches(exactLine, document: shifted), "different explicit file offset does not match by text alone")
    check(QQMusicFullCache.matches(live(offsetDocument.lines[0]), document: shifted), "explicitly adjusted real word timings match")

    let largeRows = (0..<800).map { index -> String in
        let time = (index + 1) * 1000
        return "[\(time),500]Whole row \(String(format: "%04d", index)) 完整(\(time),500)"
    }.joined(separator: "\n")
    let largeHex = try ciphertext(largeRows)
    let largeBlob = try archived(largeHex)
    let decodedLarge = QQMusicQRCDecoder.decode(hex: largeHex, duration: 803)!
    check(decodedLarge.lrc.utf8.count > 16 * 1024 && decodedLarge.lines.count == 800,
          "synthetic full document exceeds the 16 KiB transport budget")
    rejectedAsTooLarge("oversized standard QRC is rejected whole rather than truncated") {
        _ = try read([("12345.qrc", largeBlob)], duration: 803_000)
    }
    rejectedAsTooLarge("oversized preferred QRC cannot fall back to a smaller lower-priority version") {
        _ = try read([("12345_ID3.qrc", largeBlob), ("12345.qrc", blob)], duration: 803_000)
    }
    let completeRows = largeRows.components(separatedBy: "\n").prefix(200).joined(separator: "\n")
    let complete = try read([("12345.qrc", try archived(ciphertext(completeRows)))], duration: 203_000)
    check(complete.lyrics.utf8.count <= 16 * 1024 && complete.document.lines.count == 200 &&
          complete.document.lines.last?.text == "Whole row 0199 完整",
          "a complete document within budget preserves all rows including its ending")
    check(complete.lyrics == complete.document.lrc && complete.lyrics.hasSuffix("Whole row 0199 完整"),
          "forwarded LRC contains the full within-budget ending")
    check(QQMusicFullCache.matches(live(complete.document.lines[199]), document: complete),
          "the final real line remains matchable in a complete cached document")

    // Foundation may preserve the /var alias even after resolvingSymlinksInPath.
    // The source fixture must satisfy the reader's existing O_NOFOLLOW policy.
    let temporaryRoot = FileManager.default.temporaryDirectory.resolvingSymlinksInPath()
    guard let canonicalRoot = realpath(temporaryRoot.path, nil) else { throw TestFailure.fixture }
    defer { free(canonicalRoot) }
    let root = URL(fileURLWithPath: String(cString: canonicalRoot), isDirectory: true)
        .appendingPathComponent("qq-full-cache-tests-" + UUID().uuidString)
    try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
    defer { try? FileManager.default.removeItem(at: root) }
    let path = root.appendingPathComponent("synthetic %#?.sqlite").path
    var fileDatabase: OpaquePointer?
    guard sqlite3_open(path, &fileDatabase) == SQLITE_OK, let fileDatabase else { throw TestFailure.fixture }
    try createCache(fileDatabase, entries: [("12345.qrc", blob)])
    sqlite3_close(fileDatabase)
    let before = try Data(contentsOf: URL(fileURLWithPath: path))
    let namesBefore = try FileManager.default.contentsOfDirectory(atPath: root.path).sorted()
    let fromPath = try QQMusicFullCache.read(databasePath: path, songID: "12345", durationMilliseconds: 10_000)
    check(fromPath.lyrics == expectedLyrics, "explicit test-owned database path reads the same exact full cache")
    check(try Data(contentsOf: URL(fileURLWithPath: path)) == before &&
          FileManager.default.contentsOfDirectory(atPath: root.path).sorted() == namesBefore,
          "read-only path helper leaves the synthetic source and directory unchanged")
    print("QQ full-cache checks passed: \(checks); synthetic data only")
} catch {
    fputs("QQ full-cache test failed after \(checks) checks: \(error)\n", stderr)
    exit(1)
}
