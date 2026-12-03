import Foundation

var checks = 0
func check(_ condition: @autoclosure () -> Bool, _ label: String) {
    checks += 1
    guard condition() else { fatalError("QQ playback identity synthetic check failed: " + label) }
}
let fixtures = URL(fileURLWithPath: CommandLine.arguments[1], isDirectory: true)
func data(_ name: String) -> Data { try! Data(contentsOf: fixtures.appendingPathComponent(name + ".bplist")) }
func read(_ name: String) -> [QQMusicPlaybackEntry] { try! QQMusicPlaybackArchive.entries(from: data(name)) }
func reject(_ name: String) {
    do { _ = try QQMusicPlaybackArchive.entries(from: data(name)); check(false, "must reject " + name) }
    catch { check(true, "rejected " + name) }
}
let rows = read("valid")
let expected = QQMusicLyricsTrack(title: "Synthetic A", artist: "Artist", album: "Album", durationMilliseconds: 120000)
let path = "/tmp/qq/synthetic.mflac"
check(rows.count == 1, "one explicitly reachable SongInfo")
check(rows.first?.songID == "123", "integer song ID remains exact decimal")
check(rows.first?.mediaPath == path, "observed download path retained verbatim")
check(rows.first?.track == expected, "descriptor and millisecond duration retained")
check(read("mutable") == rows, "observed NSMutableString wrappers use only NS.string")
check(read("ex-list") == rows, "explicit exListData SongInfo supported")
check(read("precise-id").first?.songID == "9007199254740993", "large integer ID never passes through Double")
let old = read("old-index")
check(old.count == 2 && QQMusicPlaybackArchive.select(entries: old, openReadPaths: [path], expected: expected) == rows.first,
      "stale LastPlayingIndex does not control selection")
let selected = QQMusicPlaybackArchive.select(entries: rows, openReadPaths: [path], expected: expected)
check(selected == rows.first, "exact open path then coherent description selects")
check(QQMusicPlaybackArchive.select(entries: rows, openReadPaths: [], expected: expected) == nil, "metadata cannot replace missing read descriptor")
check(QQMusicPlaybackArchive.select(entries: rows, openReadPaths: [path + ".old"], expected: expected) == nil, "no path prefix matching")
check(QQMusicPlaybackArchive.select(entries: rows, openReadPaths: [path.uppercased()], expected: expected) == nil, "no case-fold path matching")
check(QQMusicPlaybackArchive.select(entries: old, openReadPaths: [path, "/tmp/qq/other.mmp4"], expected: expected) == nil,
      "two open music identities rejected before metadata can filter ambiguity")
check(QQMusicPlaybackArchive.select(entries: rows + rows, openReadPaths: [path], expected: expected) == rows.first,
      "identical queue duplicates do not invent different identities")
let otherID = QQMusicPlaybackEntry(songID: "456", mediaPath: path, track: expected)
check(QQMusicPlaybackArchive.select(entries: rows + [otherID], openReadPaths: [path], expected: expected) == nil,
      "one path assigned to two song IDs rejected")
let alternate = QQMusicLyricsTrack(title: "Another recording", artist: "Artist", album: "Album", durationMilliseconds: 120000)
let samePathOtherDescription = QQMusicPlaybackEntry(songID: "456", mediaPath: path, track: alternate)
check(QQMusicPlaybackArchive.select(entries: rows + [samePathOtherDescription], openReadPaths: [path], expected: expected) == nil,
      "metadata cannot erase same-path identity conflict")
for candidate in [
    QQMusicLyricsTrack(title: "Synthetic B", artist: "Artist", album: "Album", durationMilliseconds: 120000),
    QQMusicLyricsTrack(title: "Synthetic A", artist: "Other Artist", album: "Album", durationMilliseconds: 120000),
    QQMusicLyricsTrack(title: "Synthetic A", artist: "Artist", album: "Other Album", durationMilliseconds: 120000),
    QQMusicLyricsTrack(title: "synthetic a", artist: "Artist", album: "Album", durationMilliseconds: 120000),
    QQMusicLyricsTrack(title: "Synthetic A", artist: "Artist", album: "Album", durationMilliseconds: 122001),
    QQMusicLyricsTrack(title: "Synthetic A", artist: "Artist", album: "Album", durationMilliseconds: 0),
    QQMusicLyricsTrack(title: "Synthetic A", artist: "Artist", album: "Album", durationMilliseconds: Int64.max)
] {
    check(QQMusicPlaybackArchive.select(entries: rows, openReadPaths: [path], expected: candidate) == nil,
          "direct descriptor or duration mismatch cannot use matching audio path")
}
let roundedDuration = QQMusicLyricsTrack(title: "Synthetic A", artist: "Artist", album: "Album", durationMilliseconds: 122000)
check(QQMusicPlaybackArchive.select(entries: rows, openReadPaths: [path], expected: roundedDuration) == rows.first,
      "explicit two-second source duration rounding tolerance")
let unicodePath = "/tmp/qq/café.mflac"
let unicodeEntry = QQMusicPlaybackEntry(songID: "123", mediaPath: unicodePath, track: expected)
check(QQMusicPlaybackArchive.select(entries: [unicodeEntry], openReadPaths: ["/tmp/qq/cafe\u{0301}.mflac"], expected: expected) == nil,
      "path intersection compares actual UTF8 rather than canonical String equality")
check(QQMusicPlaybackArchive.select(entries: [QQMusicPlaybackEntry(songID: "00123", mediaPath: path, track: expected)],
      openReadPaths: [path], expected: expected) == nil, "typed input cannot bypass numeric ID validation")
check(QQMusicPlaybackArchive.select(entries: Array(repeating: rows[0], count:10001), openReadPaths:[path], expected:expected) == nil,
      "typed entry count bounded")
let manyPaths = Set((0...64).map { "/tmp/qq/\($0).mflac" })
check(QQMusicPlaybackArchive.select(entries: rows, openReadPaths: manyPaths, expected: expected) == nil, "observed path count bounded")
for name in ["id-bool","id-string","id-float","id-zero","id-negative","duration-bool","duration-zero","duration-negative",
             "duration-nan","duration-huge","duration-tiny","relative","parent-path","dot-path","double-slash","nul-path",
             "title-nul","title-long","path-long","songpath-only","unreachable-song","fake-uid-field"] {
    check(read(name).isEmpty, "unsupported/malformed record is not an identity: " + name)
}
for name in ["fake-uid-root","fake-uid-row","uid-out-of-range","uid-self-cycle","container-cycle","name-cycle","string-cycle",
             "too-many-entries","too-many-objects","bool-version","wrong-archiver","wrong-root-key","list-cycle","wrong-row-class"] {
    reject(name)
}
do { _ = try QQMusicPlaybackArchive.entries(from: Data()); check(false, "empty archive") }
catch { check(true, "empty archive bounded") }
do { _ = try QQMusicPlaybackArchive.entries(from: Data(repeating:0,count:QQMusicPlaybackArchive.maximumArchiveBytes+1)); check(false,"large archive") }
catch { check(true,"large archive bounded before parsing") }
do { _ = try QQMusicPlaybackArchive.entries(from: data("valid").prefix(32)); check(false,"truncated archive") }
catch { check(true,"truncated archive rejected") }
print("QQ playback archive identity: \(checks) synthetic checks passed; no player files, paths or IDs read")
