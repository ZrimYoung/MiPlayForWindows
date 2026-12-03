import Foundation

// Pure lifecycle/admission tests and test-owned lyric documents only. This
// executable never discovers QQ, opens its files, or invokes the player.
var checks = 0
func check(_ condition: @autoclosure () -> Bool, _ message: String) {
    checks += 1
    guard condition() else { fputs("FAIL: \(message)\n", stderr); exit(1) }
}
struct Metadata: Equatable {
    let database: Int
    let wal: Int?
}
let first = Metadata(database: 1, wal: nil)
let written = Metadata(database: 1, wal: 2)
func document(_ text: String, start: Int) -> QQMusicFullCache.Document {
    let value = QQMusicQRCDecoder.Document(lines: [
        .init(startMilliseconds: start, durationMilliseconds: 500,
              words: [.init(startMilliseconds: start, durationMilliseconds: 500, text: text)]),
        .init(startMilliseconds: start + 1000, durationMilliseconds: 500,
              words: [.init(startMilliseconds: start + 1000, durationMilliseconds: 500, text: "second line")])
    ])
    return .init(document: value, lyrics: value.lrc, cacheKind: "_ID3.qrc")
}
func live(_ text: String, start: Int64) -> QQMusicLyricsLine {
    .init(text: text, words: [.init(text: text, startMilliseconds: start, durationMilliseconds: 500)])
}

// Regression: the exact same bound song ID initially has an old but decodable
// high-priority version. QQ later writes the right version to WAL; admission
// permits another read, and the new live sentence verifies the complete result.
do {
    var policy = QQMusicFullCacheReloadPolicy<Metadata>()
    let old = document("old recording", start: 1000)
    let updated = document("current recording", start: 1500)
    let line = live("current recording", start: 1500)
    check(policy.shouldProbe(at: 0, hasLine: true), "initial fresh sentence starts a metadata probe")
    policy.beganProbe(at: 0)
    check(policy.shouldCopy(metadata: first), "first complete cache may be read")
    policy.beganCopy(metadata: first); policy.receivedDocument()
    let initialMatches = QQMusicFullCache.matches(line, document: old)
    policy.validated(matches: initialMatches)
    check(!initialMatches && policy.state == .mismatched, "old decodable version is not forwarded")
    check(!policy.shouldProbe(at: 2.99, hasLine: true), "new sentences cannot bypass the three-second throttle")
    check(policy.shouldProbe(at: 3, hasLine: true), "bounded poll can inspect metadata with the same live line")
    policy.beganProbe(at: 3)
    check(!policy.shouldCopy(metadata: first), "unchanged old document is not copied again")
    check(policy.copies == 1, "stat-only polling does not spend the copy budget")
    check(policy.shouldProbe(at: 6, hasLine: true), "later metadata check remains possible")
    policy.beganProbe(at: 6)
    check(policy.shouldCopy(metadata: written), "WAL creation proves a version change for the same ID")
    policy.beganCopy(metadata: written); policy.receivedDocument()
    let newMatches = QQMusicFullCache.matches(line, document: updated)
    policy.validated(matches: newMatches)
    let forwarded = newMatches ? updated.lyrics : ""
    check(policy.state == .validated && forwarded == updated.lyrics && forwarded.contains("second line"),
          "late correct version automatically forwards the whole document, not just its current line")
    check(policy.copies == 2, "late load used exactly two copies")
    check(!policy.shouldProbe(at: 60, hasLine: true), "validated whole document no longer polls the cache")
    check(policy.takePollDelay(at: 60) == nil, "validation stops automatic metadata polling")
}

// A source is captured before its first live lyric. It must not consume the
// cache budget while waiting, even if cache metadata is already available.
do {
    var policy = QQMusicFullCacheReloadPolicy<Metadata>()
    for time in [0.0, 3, 30, 1000] {
        check(!policy.shouldProbe(at: time, hasLine: false), "no fresh words means no cache read")
    }
    check(policy.copies == 0, "waiting for the first sentence preserves every copy attempt")
    check(policy.shouldProbe(at: 1001, hasLine: true), "first live sentence wakes the pinned source")
    policy.beganProbe(at: 1001)
    // Metadata/read permission may fail before copying. Do not invent a cache
    // identity or charge a copy attempt merely because the probe was attempted.
    check(policy.copies == 0, "metadata/permission failures do not count as cache copies")
    check(!policy.shouldProbe(at: 1002, hasLine: true), "failed metadata probes are also throttled")
}

// Empty/unavailable snapshots get three initial attempts. Later fresh lines can
// wake the policy after a real source change, while a strict per-song ceiling
// includes every failed read and is never reset by another live sentence.
do {
    var policy = QQMusicFullCacheReloadPolicy<Metadata>()
    for time in [0.0, 3, 6] {
        check(policy.shouldProbe(at: time, hasLine: true), "initial unavailable cache can be retried")
        policy.beganProbe(at: time)
        check(policy.shouldCopy(metadata: first), "first three empty-cache reads are admitted")
        policy.beganCopy(metadata: first); policy.copyFailed()
    }
    policy.beganProbe(at: 9)
    check(!policy.shouldCopy(metadata: first), "third failure ends unchanged-cache automatic copying")
    check(policy.copies == 3, "failed copies are charged to the source budget")
    for index in 4...8 {
        let now = Double(index * 3)
        let changed = Metadata(database: index, wal: index)
        check(policy.shouldProbe(at: now, hasLine: true), "fresh sentence can inspect newly changed cache")
        policy.beganProbe(at: now)
        check(policy.shouldCopy(metadata: changed), "changed source can wake an exhausted initial retry phase")
        policy.beganCopy(metadata: changed); policy.copyFailed()
    }
    check(policy.copies == 8, "all same-song copies share one hard budget")
    check(!policy.shouldProbe(at: 1000, hasLine: true), "new metadata cannot exceed eight same-song reads")
    check(!policy.shouldCopy(metadata: Metadata(database: 999, wal: 999)), "copy admission also enforces the hard ceiling")
    check(policy.takePollDelay(at: 1000) == nil, "copy budget exhaustion stops timers")
    let nextSong = QQMusicFullCacheReloadPolicy<Metadata>()
    check(nextSong.copies == 0 && nextSong.shouldCopy(metadata: first), "only a new source generation obtains a new budget")
}

// Once a whole version was forwarded, a later mismatching live sentence must
// clear it and remain closed for that source generation. A new cache variant or
// a later matching sentence cannot rescue a potentially mixed full document.
do {
    var policy = QQMusicFullCacheReloadPolicy<Metadata>()
    policy.beganCopy(metadata: first); policy.receivedDocument(); policy.validated(matches: true)
    check(policy.state == .validated, "document can first become verified")
    policy.validated(matches: false)
    check(policy.state == .rejected, "post-validation conflict permanently clears this source generation")
    check(!policy.shouldProbe(at: 100, hasLine: true) && !policy.shouldCopy(metadata: written),
          "post-validation conflict never reads another same-song variant")
    policy.validated(matches: true)
    check(policy.state == .rejected, "another matching line cannot restore an already rejected full document")
    check(policy.takePollDelay(at: 100) == nil, "rejected generation leaves no retry timer")
}

// Bounded metadata-only ticks also cover a slow writer while the same sentence
// remains current/paused. They do not copy unchanged content or poll forever.
do {
    var policy = QQMusicFullCacheReloadPolicy<Metadata>()
    policy.beganCopy(metadata: first); policy.receivedDocument(); policy.validated(matches: false)
    for _ in 0..<6 { check(policy.takePollDelay(at: 0) == 3, "first six metadata ticks are three seconds apart") }
    for _ in 0..<6 { check(policy.takePollDelay(at: 0) == 30, "late loading gets six low-frequency metadata ticks") }
    check(policy.takePollDelay(at: 0) == nil && policy.scheduledPolls == 12, "metadata polling is finite")
    check(policy.copies == 1 && !policy.shouldCopy(metadata: first), "twelve unchanged stat ticks do not duplicate a cache")
    check(policy.shouldProbe(at: 1000, hasLine: true) && policy.shouldCopy(metadata: written),
          "fresh line plus changed metadata can still wake the source after finite ticks")
}

print("QQ full cache reload: \(checks) checks passed")
