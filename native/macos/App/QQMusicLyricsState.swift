import Foundation

/// A single current cue from QQ's direct stream, never a cache/title lookup.
/// Keeps no full-song history and never manufactures timing for unseen lines.
struct QQMusicLyricsState {
    private(set) var expectedTrack: QQMusicLyricsTrack?
    private(set) var lyrics = ""
    private(set) var status = "等待 QQ 音乐播放"
    private(set) var sourceRevision: UInt64 = 0
    var currentLine: QQMusicLyricsLine? { current }
    var verifiedSource: Bool {
        guard songMatches, let duration, let expectedTrack else { return false }
        return abs(duration - expectedTrack.durationMilliseconds) <= 2000
    }

    private var expectedPosition: Int64?
    private var expectedPlaying = false
    private var song: QQMusicLyricsSong?
    private var position: Int64?
    private var duration: Int64?
    private var progressAt: TimeInterval?
    private var streamPlaying: Bool?
    private var discardCachedLyric = true
    private var pending: QQMusicLyricsLine?
    private var current: QQMusicLyricsLine?
    private let windowGrace: Int64 = 1500

    mutating func setExpected(track: QQMusicLyricsTrack?, positionMilliseconds: Int64?, playing: Bool, at: TimeInterval) {
        guard let track, !track.title.isEmpty, track.durationMilliseconds > 0,
              track.durationMilliseconds <= QQMusicLyricsProtocol.maxTrackMilliseconds,
              QQMusicLyricsProtocol.text(track.title, maximum: 4096) != nil,
              QQMusicLyricsProtocol.text(track.artist, maximum: 4096) != nil,
              QQMusicLyricsProtocol.text(track.album, maximum: 4096) != nil else {
            expectedTrack = nil; clearTransport(); status = "等待 QQ 音乐播放"; return
        }
        let changed = expectedTrack.map { !sameRecording($0, track) } ?? true
        expectedTrack = track
        expectedPlaying = playing
        expectedPosition = positionMilliseconds.flatMap { $0 >= 0 && $0 <= track.durationMilliseconds + 2000 ? $0 : nil }
        if changed { clearCue(); status = "等待 QQ 下一句歌词" }
        guard songMatches else { clearCue(); status = "等待 QQ 与系统曲目信息一致"; return }
        if let current, let expectedPosition, playing, !inWindow(current, position: expectedPosition) {
            // A system seek may arrive before the stream's next progress event.
            clearCue(); status = "等待 QQ 跳转后的歌词"
        }
        refresh(at: at)
    }

    mutating func receive(_ event: QQMusicLyricsEvent, at: TimeInterval) {
        switch event {
        case .loginReply(let code):
            if code != 0 { clearTransport(); status = "QQ 歌词接口未接受连接" }
        case .song(let incoming):
            // A notification is a recording boundary even for an identical
            // title/artist/album (for example a repeated track).
            sourceRevision &+= 1
            song = incoming; position = nil; duration = nil; progressAt = nil
            streamPlaying = nil; discardCachedLyric = true; clearCue()
            status = songMatches ? "等待 QQ 下一句歌词" : "等待 QQ 与系统曲目信息一致"
        case .progress(let incoming, let total):
            guard total > 0, total <= QQMusicLyricsProtocol.maxTrackMilliseconds,
                  incoming >= 0, incoming <= total + 2000, at.isFinite else {
                clearCue(); position = nil; duration = nil; status = "QQ 歌词进度暂不可用"; return
            }
            if let old = position, let previousAt = progressAt {
                let elapsed = max(0, at - previousAt) * 1000
                let forwardLimit = max(3000.0, elapsed + 2000)
                if incoming < old - 1500 || Double(incoming - old) > forwardLimit {
                    clearCue(); status = "等待 QQ 跳转后的歌词"
                }
            }
            position = incoming; duration = total; progressAt = at
            refresh(at: at)
        case .lyric(let line):
            guard song != nil else { return }
            if discardCachedLyric {
                // QQ reuses this value in initial sync and while the next
                // recording loads. Wait for a subsequent direct lyric event.
                discardCachedLyric = false; clearCue(); status = "等待 QQ 下一句歌词"; return
            }
            if line.text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                clearCue(); status = "QQ 当前没有歌词"; return
            }
            guard valid(line) else { clearCue(); status = "QQ 当前句没有可读取时间轴"; return }
            pending = line
            refresh(at: at)
        case .status(let value):
            // 2 is a transient/buffering value observed at track changes;
            // do not turn it into a guessed pause or stop transition.
            if value == 3 { streamPlaying = true }
            else if value == 4 { streamPlaying = false }
        }
    }

    mutating func disconnect() {
        clearTransport()
        status = expectedTrack == nil ? "等待 QQ 音乐播放" : "QQ 歌词连接已断开"
    }

    private var songMatches: Bool {
        guard let expectedTrack, let song else { return false }
        return expectedTrack.title == song.title && expectedTrack.artist == song.artist && expectedTrack.album == song.album
    }

    private func sameRecording(_ left: QQMusicLyricsTrack, _ right: QQMusicLyricsTrack) -> Bool {
        left.title == right.title && left.artist == right.artist && left.album == right.album &&
            abs(left.durationMilliseconds - right.durationMilliseconds) <= 2000
    }

    private mutating func clearCue() { lyrics = ""; pending = nil; current = nil }

    private mutating func clearTransport() {
        sourceRevision &+= 1
        clearCue(); song = nil; position = nil; duration = nil; progressAt = nil
        streamPlaying = nil; discardCachedLyric = true; expectedPosition = nil
    }

    private func valid(_ line: QQMusicLyricsLine) -> Bool {
        guard !line.words.isEmpty, line.words.count <= QQMusicLyricsProtocol.maxWords,
              QQMusicLyricsProtocol.text(line.text, maximum: QQMusicLyricsProtocol.maxTextBytes) != nil else { return false }
        var previous: Int64 = -1
        let maximum = QQMusicLyricsProtocol.maxTrackMilliseconds + 2000
        for word in line.words {
            guard word.startMilliseconds >= 0, word.startMilliseconds <= maximum,
                  word.durationMilliseconds >= 0, word.durationMilliseconds <= maximum - word.startMilliseconds,
                  word.startMilliseconds >= previous,
                  QQMusicLyricsProtocol.text(word.text, maximum: 4096) != nil else { return false }
            previous = word.startMilliseconds
        }
        return true
    }

    private func bounds(_ line: QQMusicLyricsLine) -> (start: Int64, end: Int64) {
        (line.words.first?.startMilliseconds ?? 0,
         line.words.map { $0.startMilliseconds + $0.durationMilliseconds }.max() ?? 0)
    }

    private func inWindow(_ line: QQMusicLyricsLine, position: Int64) -> Bool {
        let value = bounds(line)
        return position >= max(0, value.start - windowGrace) && position <= value.end + windowGrace
    }

    private mutating func refresh(at: TimeInterval) {
        guard songMatches else { clearCue(); status = "等待 QQ 与系统曲目信息一致"; return }
        guard let expectedTrack, let duration, let position else {
            current = nil; lyrics = ""; status = "等待 QQ 歌词进度"; return
        }
        guard abs(duration - expectedTrack.durationMilliseconds) <= 2000 else {
            clearCue(); status = "等待 QQ 歌词进度"; return
        }
        if let current, (streamPlaying ?? expectedPlaying), !inWindow(current, position: position) {
            self.current = nil; lyrics = ""; status = "等待 QQ 下一句歌词"
        }
        guard let line = pending else { return }
        guard let lastProgress = progressAt, at.isFinite, at >= lastProgress,
              at - lastProgress <= 8 || !(streamPlaying ?? expectedPlaying) else {
            pending = nil; current = nil; lyrics = ""; status = "等待 QQ 歌词进度"; return
        }
        let time = bounds(line)
        guard time.end <= duration + 2000 else {
            pending = nil; current = nil; lyrics = ""; status = "QQ 词时间超出当前曲目"; return
        }
        guard inWindow(line, position: position) else {
            if position > time.end + windowGrace { pending = nil }
            current = nil; lyrics = ""; status = "等待 QQ 当前进度的歌词"; return
        }
        if let expectedPosition, abs(expectedPosition - position) > 8000 {
            lyrics = ""; current = nil; status = "等待系统播放进度更新"; return
        }
        // Flatten a multiline QQ display into one cue at the supplied time.
        // Its wording is retained; no machine translation or new timing is made.
        let text = line.text.components(separatedBy: .newlines).joined(separator: " · ")
            .replacingOccurrences(of: "\t", with: " ")
        let centiseconds = time.start / 10
        let value = String(format: "[%02lld:%02lld.%02lld]", centiseconds / 6000,
                           (centiseconds / 100) % 60, centiseconds % 100) + text
        guard value.utf8.count <= 16 * 1024 else {
            pending = nil; clearCue(); status = "QQ 歌词超过传输大小限制"; return
        }
        current = line; pending = nil; lyrics = value
        status = "已直接读取 QQ 实时当前句"
    }
}
