import Foundation
import CoreFoundation

struct QQMusicLyricsTrack: Equatable {
    let title: String
    let artist: String
    let album: String
    let durationMilliseconds: Int64
}

struct QQMusicLyricsSong: Equatable {
    let title: String
    let artist: String
    let album: String
}

struct QQMusicLyricsWord: Equatable {
    let text: String
    let startMilliseconds: Int64
    let durationMilliseconds: Int64
}

struct QQMusicLyricsLine: Equatable {
    let text: String
    let words: [QQMusicLyricsWord]
}

enum QQMusicLyricsEvent: Equatable {
    case loginReply(Int)
    case song(QQMusicLyricsSong)
    case progress(playtimeMilliseconds: Int64, durationMilliseconds: Int64)
    case lyric(QQMusicLyricsLine)
    case status(Int)
}

/// QQ's local observation protocol. Its sole outbound message registers an
/// observer; no player-control command can be selected by the caller.
enum QQMusicLyricsProtocol {
    static let maxFrameBytes = 128 * 1024
    static let maxTrackMilliseconds: Int64 = 86_400_000
    static let maxTextBytes = 12 * 1024
    static let maxWords = 2048
    static let loginFrame = Data(#"{"cmd":"login","params":{"appName":"MiPlay","appKey":"miplay-readonly-lyrics"}}"#.utf8) + Data([10])

    static func decodeLine(_ data: Data) -> QQMusicLyricsEvent? {
        guard !data.isEmpty, data.count <= maxFrameBytes,
              let object = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else { return nil }
        if object["reply"] as? String == "login" {
            guard let code = integer(object["code"], range: -1_000_000...1_000_000) else { return nil }
            return .loginReply(Int(code))
        }
        guard let kind = object["notify"] as? String, let fields = object["data"] as? [String: Any] else { return nil }
        switch kind {
        case "song":
            guard let title = text(fields["title"], maximum: 4096), !title.isEmpty,
                  let artist = text(fields["singer"], maximum: 4096),
                  let album = text(fields["album"], maximum: 4096) else { return nil }
            // Artwork URLs and all unknown fields are deliberately unused.
            return .song(QQMusicLyricsSong(title: title, artist: artist, album: album))
        case "progress":
            guard let duration = integer(fields["duration"], range: 1...maxTrackMilliseconds),
                  let position = integer(fields["playtime"], range: 0...(duration + 2000)) else { return nil }
            return .progress(playtimeMilliseconds: position, durationMilliseconds: duration)
        case "status":
            guard let value = integer(fields["value"], range: 0...65535) else { return nil }
            return .status(Int(value))
        case "lyric":
            guard let value = text(fields["text"], maximum: maxTextBytes) else { return nil }
            let raw: [Any]
            if let list = fields["karaoke"] as? [Any] { raw = list }
            else if fields["karaoke"] == nil { raw = [] }
            else { return nil }
            guard raw.count <= maxWords else { return nil }
            var words: [QQMusicLyricsWord] = []
            for item in raw {
                guard let word = item as? [String: Any],
                      let content = text(word["text"], maximum: 4096),
                      let start = integer(word["start"], range: 0...(maxTrackMilliseconds + 2000)),
                      let duration = integer(word["duration"], range: 0...(maxTrackMilliseconds + 2000)),
                      duration <= maxTrackMilliseconds + 2000 - start else { return nil }
                words.append(QQMusicLyricsWord(text: content, startMilliseconds: start, durationMilliseconds: duration))
            }
            return .lyric(QQMusicLyricsLine(text: value, words: words))
        default:
            return nil
        }
    }

    static func text(_ value: Any?, maximum: Int) -> String? {
        guard let value = value as? String, value.utf8.count <= maximum,
              !value.unicodeScalars.contains(where: {
                  CharacterSet.controlCharacters.contains($0) && $0 != "\n" && $0 != "\r" && $0 != "\t"
              }) else { return nil }
        return value
    }

    private static func integer(_ value: Any?, range: ClosedRange<Int64>) -> Int64? {
        guard let number = value as? NSNumber, CFGetTypeID(number) != CFBooleanGetTypeID() else { return nil }
        let real = number.doubleValue
        guard real.isFinite, real.rounded(.towardZero) == real,
              real >= Double(range.lowerBound), real <= Double(range.upperBound) else { return nil }
        return Int64(real)
    }
}

/// Byte framing must finish before UTF-8 decoding; a scalar may span receives.
struct QQMusicLyricsFramer {
    enum FrameError: Error { case tooLarge }
    static let maxFrameBytes = QQMusicLyricsProtocol.maxFrameBytes
    private var buffer = Data()

    mutating func append(_ input: Data) throws -> [Data] {
        guard input.count <= 4 * Self.maxFrameBytes else { reset(); throw FrameError.tooLarge }
        buffer.append(input)
        var result: [Data] = []
        var start = buffer.startIndex
        for index in buffer.indices where buffer[index] == 10 {
            guard buffer.distance(from: start, to: index) <= Self.maxFrameBytes else { reset(); throw FrameError.tooLarge }
            var frame = Data(buffer[start..<index])
            if frame.last == 13 { frame.removeLast() }
            if !frame.isEmpty { result.append(frame) }
            start = buffer.index(after: index)
        }
        guard buffer.distance(from: start, to: buffer.endIndex) <= Self.maxFrameBytes else { reset(); throw FrameError.tooLarge }
        if start != buffer.startIndex { buffer.removeSubrange(buffer.startIndex..<start) }
        return result
    }

    mutating func reset() { buffer.removeAll(keepingCapacity: false) }
}
