import Foundation
import zlib

/// Offline decoder for QQ Music's archived hexadecimal QRC payloads.
/// Does not read files, locate tracks, access accounts, or make requests.
/// The QQ-specific DES tables and transform are a Swift adaptation of
/// https://github.com/jixunmoe-go/qrc/tree/main/internal/des (MIT).
/*
MIT License

Copyright (c) 2023 Jixun Wu

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
*/

enum QQMusicQRCDecoder {
    static let maximumCiphertextBytes = 1024 * 1024
    static let maximumXMLBytes = 2 * 1024 * 1024
    struct Word: Equatable {
        let startMilliseconds: Int
        let durationMilliseconds: Int
        let text: String
    }
    struct Line: Equatable {
        let startMilliseconds: Int
        let durationMilliseconds: Int
        let words: [Word]
        var text: String { words.map(\.text).joined() }
    }
    struct Document: Equatable {
        let lines: [Line]
        var lrc: String {
            lines.map { line in
                let centiseconds = line.startMilliseconds / 10
                return String(format: "[%02d:%02d.%02d]", centiseconds / 6000,
                              (centiseconds / 100) % 60, centiseconds % 100) + line.text
            }.joined(separator: "\n")
        }
    }

    /// `duration` is the separately verified current track length in seconds.
    /// This method validates timing only; the caller must establish exact song identity.
    static func decode(hex: String, duration: Double) -> Document? {
        guard duration.isFinite, duration > 0, duration <= 86400,
              !hex.isEmpty, hex.utf8.count <= maximumCiphertextBytes * 2,
              hex.utf8.count % 16 == 0 else { return nil }
        let input = Array(hex.utf8)
        var bytes = [UInt8](); bytes.reserveCapacity(input.count / 2)
        func digit(_ value: UInt8) -> UInt8? {
            switch value {
            case 48...57: return value - 48
            case 65...70: return value - 55
            case 97...102: return value - 87
            default: return nil
            }
        }
        for offset in stride(from: 0, to: input.count, by: 2) {
            guard let high = digit(input[offset]), let low = digit(input[offset + 1]) else { return nil }
            bytes.append((high << 4) | low)
        }
        // QQ's altered S-boxes and byte order are incompatible with platform 3DES.
        for (key, encrypt) in [("!@#)(NHL", false), ("123ZXC!@", true), ("!@#)(*$%", false)] {
            guard let transformed = QQMusicDES.transform(bytes, key: Array(key.utf8), encrypt: encrypt) else { return nil }
            bytes = transformed
        }
        guard let xml = inflateZlib(bytes) else { return nil }
        return parseXML(xml, duration: duration)
    }

    static func parseXML(_ xml: Data, duration: Double) -> Document? {
        guard !xml.isEmpty, xml.count <= maximumXMLBytes,
              duration.isFinite, duration > 0, duration <= 86400,
              let string = String(data: xml, encoding: .utf8),
              !string.contains("<!") else { return nil }
        // QRC can put literal line breaks inside LyricContent. XML attribute
        // normalization would replace them with spaces and erase row boundaries.
        // Preserve only those existing breaks as character references; no timing
        // or line boundary is inferred from a progress control or song text.
        guard let preserved = preservingAttributeLineBreaks(xml) else { return nil }
        let delegate = QRCXMLReader()
        let parser = XMLParser(data: preserved)
        parser.shouldResolveExternalEntities = false
        parser.delegate = delegate
        guard parser.parse(), !delegate.invalid, let content = delegate.content else { return nil }
        return parseContent(content, duration: duration)
    }

    private static func preservingAttributeLineBreaks(_ xml: Data) -> Data? {
        var result = Data(); result.reserveCapacity(xml.count)
        var inTag = false
        var quote: UInt8?
        for byte in xml {
            if let delimiter = quote {
                if byte == delimiter { quote = nil }
                if byte == 10 { result.append(contentsOf: "&#10;".utf8) }
                else if byte == 13 { result.append(contentsOf: "&#13;".utf8) }
                else { result.append(byte) }
            } else {
                if byte == 60 { inTag = true }
                else if byte == 62 { inTag = false }
                else if inTag && (byte == 34 || byte == 39) { quote = byte }
                result.append(byte)
            }
            guard result.count <= maximumXMLBytes else { return nil }
        }
        return result
    }

    private static func inflateZlib(_ bytes: [UInt8]) -> Data? {
        guard !bytes.isEmpty else { return nil }
        var stream = z_stream()
        guard inflateInit_(&stream, ZLIB_VERSION, Int32(MemoryLayout<z_stream>.size)) == Z_OK else { return nil }
        defer { inflateEnd(&stream) }
        var output = [UInt8](repeating: 0, count: maximumXMLBytes + 1)
        let result: Int32 = bytes.withUnsafeBufferPointer { source in
            output.withUnsafeMutableBufferPointer { target in
                stream.next_in = UnsafeMutablePointer(mutating: source.baseAddress!)
                stream.avail_in = uInt(source.count)
                stream.next_out = target.baseAddress!
                stream.avail_out = uInt(target.count)
                return inflate(&stream, Z_FINISH)
            }
        }
        guard result == Z_STREAM_END, stream.total_out > 0,
              stream.total_out <= maximumXMLBytes else { return nil }
        // QRC encrypts complete 8-byte blocks. Only a short zero-filled tail is allowed.
        let consumed = Int(stream.total_in)
        guard consumed <= bytes.count, bytes.count - consumed < 8,
              bytes[consumed...].allSatisfy({ $0 == 0 }) else { return nil }
        return Data(output.prefix(Int(stream.total_out)))
    }

    private static func parseContent(_ content: String, duration: Double) -> Document? {
        let linePattern = try! NSRegularExpression(pattern: #"^\[([0-9]{1,9}),([0-9]{1,9})\](.*)$"#)
        let wordPattern = try! NSRegularExpression(pattern: #"\(([0-9]{1,9}),([0-9]{1,9})\)"#)
        let metadataPattern = try! NSRegularExpression(pattern: #"^\[(?:ar|ti|al|by|id|qq|total|length):[^\r\n]*\]$"#)
        let offsetPattern = try! NSRegularExpression(pattern: #"^\[offset:([+-]?[0-9]+)\]$"#,
                                                    options: .caseInsensitive)
        let maxTime = Int((duration + 2) * 1000)
        let rows = content.components(separatedBy: .newlines)
        var timestampOffset = 0, sawOffset = false
        // QQ applies the file's explicit mOffset to both line and word times.
        // Read it before any timed row so its position cannot change the result.
        // A correction larger than the verified track timeline is not trusted.
        for raw in rows {
            let source = raw as NSString
            guard source.length <= 65536 else { return nil }
            let range = NSRange(location: 0, length: source.length)
            if let match = offsetPattern.firstMatch(in: raw, range: range) {
                guard !sawOffset,
                      let value = Int(source.substring(with: match.range(at: 1))),
                      value >= -maxTime, value <= maxTime else { return nil }
                timestampOffset = value
                sawOffset = true
            }
        }
        func adjustedTime(_ text: String) -> Int? {
            guard let rawTime = Int(text) else { return nil }
            let result = rawTime.subtractingReportingOverflow(timestampOffset)
            guard !result.overflow, result.partialValue >= 0 else { return nil }
            return result.partialValue
        }
        var lines = [Line](), totalWords = 0
        for raw in rows {
            if raw.trimmingCharacters(in: .whitespaces).isEmpty { continue }
            let source = raw as NSString
            guard source.length <= 65536 else { return nil }
            let range = NSRange(location: 0, length: source.length)
            if metadataPattern.firstMatch(in: raw, range: range) != nil ||
                offsetPattern.firstMatch(in: raw, range: range) != nil { continue }
            guard lines.count < 10000,
                  let match = linePattern.firstMatch(in: raw, range: range),
                  let start = adjustedTime(source.substring(with: match.range(at: 1))),
                  let length = Int(source.substring(with: match.range(at: 2))),
                  start <= maxTime, length <= maxTime - start,
                  start >= (lines.last?.startMilliseconds ?? 0) else { return nil }
            let body = source.substring(with: match.range(at: 3)) as NSString
            let bodyRange = NSRange(location: 0, length: body.length)
            let matches = wordPattern.matches(in: body as String, range: bodyRange)
            guard !matches.isEmpty, matches.count <= 20000 - totalWords else { return nil }
            var words = [Word](), cursor = 0
            for timing in matches {
                let text = body.substring(with: NSRange(location: cursor, length: timing.range.location - cursor))
                guard !text.isEmpty, !text.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }),
                      let wordStart = adjustedTime(body.substring(with: timing.range(at: 1))),
                      let wordLength = Int(body.substring(with: timing.range(at: 2))),
                      wordStart >= start, wordStart <= start + length,
                      // QQ can keep the final syllable sounding past the
                      // declared line interval. Preserve its original end;
                      // bound it to the verified track, never clip or infer it.
                      wordLength <= maxTime - wordStart,
                      wordStart >= (words.last?.startMilliseconds ?? start) else { return nil }
                words.append(Word(startMilliseconds: wordStart, durationMilliseconds: wordLength, text: text))
                cursor = timing.range.location + timing.range.length
            }
            guard body.substring(from: cursor).trimmingCharacters(in: .whitespaces).isEmpty else { return nil }
            totalWords += words.count
            lines.append(Line(startMilliseconds: start, durationMilliseconds: length, words: words))
        }
        return lines.isEmpty ? nil : Document(lines: lines)
    }

    private final class QRCXMLReader: NSObject, XMLParserDelegate {
        var content: String?
        var invalid = false
        private var elements = [String]()
        private var sawRoot = false
        private var sawHeader = false
        private var sawLyricInfo = false

        private func reject(_ parser: XMLParser) {
            invalid = true; parser.abortParsing()
        }

        func parser(_ parser: XMLParser, didStartElement name: String, namespaceURI: String?,
                    qualifiedName qName: String?, attributes: [String: String]) {
            // Accept the usual QrcInfos/LyricInfo envelope and the documented
            // single Lyric_1 envelope. An arbitrary XML wrapper must not turn
            // otherwise unrelated data into a valid timed lyric payload.
            if elements.isEmpty {
                guard !sawRoot, name == "QrcInfos" || name == "Lyric_1" else {
                    reject(parser); return
                }
                sawRoot = true
            } else if elements == ["QrcInfos"] {
                if name == "QrcHeadInfo" {
                    guard !sawHeader else { reject(parser); return }
                    sawHeader = true
                } else if name == "LyricInfo" {
                    guard !sawLyricInfo,
                          attributes["LyricCount"] == nil || attributes["LyricCount"] == "1" else {
                        reject(parser); return
                    }
                    sawLyricInfo = true
                } else { reject(parser); return }
            } else if elements != ["QrcInfos", "LyricInfo"] || name != "Lyric_1" {
                reject(parser); return
            }
            if name == "Lyric_1" {
                guard content == nil, attributes["LyricType"] == "1",
                      let value = attributes["LyricContent"],
                      value.utf8.count <= QQMusicQRCDecoder.maximumXMLBytes else {
                    reject(parser); return
                }
                content = value
            }
            elements.append(name)
        }
        func parser(_ parser: XMLParser, didEndElement name: String, namespaceURI: String?, qualifiedName qName: String?) {
            guard elements.last == name else { reject(parser); return }
            elements.removeLast()
        }
        func parser(_ parser: XMLParser, foundCharacters string: String) {
            guard string.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
                reject(parser); return
            }
        }
        func parserDidEndDocument(_ parser: XMLParser) {
            guard sawRoot, elements.isEmpty, content != nil else { reject(parser); return }
        }
        func parser(_ parser: XMLParser, resolveExternalEntityName name: String, systemID: String?) -> Data? {
            reject(parser); return nil
        }
    }
}

/// QQ's format-specific DES variant; not a general purpose encryption API.
/// MIT source tables and algorithm: jixunmoe-go/qrc, copyright Jixun Wu (2023).
enum QQMusicDES {
    private static let key_rnd_shifts: [Int] = [1, 1, 2, 2, 2, 2, 2, 2, 1, 2, 2, 2, 2, 2, 2, 1]
    private static let large_state_shifts: [Int] = [26, 20, 14, 8, 58, 52, 46, 40]
    private static let sboxes: [[UInt8]] = [
        [14, 0, 4, 15, 13, 7, 1, 4, 2, 14, 15, 2, 11, 13, 8, 1, 3, 10, 10, 6, 6, 12, 12, 11, 5, 9, 9, 5, 0, 3, 7, 8, 4, 15, 1, 12, 14, 8, 8, 2, 13, 4, 6, 9, 2, 1, 11, 7, 15, 5, 12, 11, 9, 3, 7, 14, 3, 10, 10, 0, 5, 6, 0, 13],
        [15, 3, 1, 13, 8, 4, 14, 7, 6, 15, 11, 2, 3, 8, 4, 15, 9, 12, 7, 0, 2, 1, 13, 10, 12, 6, 0, 9, 5, 11, 10, 5, 0, 13, 14, 8, 7, 10, 11, 1, 10, 3, 4, 15, 13, 4, 1, 2, 5, 11, 8, 6, 12, 7, 6, 12, 9, 0, 3, 5, 2, 14, 15, 9],
        [10, 13, 0, 7, 9, 0, 14, 9, 6, 3, 3, 4, 15, 6, 5, 10, 1, 2, 13, 8, 12, 5, 7, 14, 11, 12, 4, 11, 2, 15, 8, 1, 13, 1, 6, 10, 4, 13, 9, 0, 8, 6, 15, 9, 3, 8, 0, 7, 11, 4, 1, 15, 2, 14, 12, 3, 5, 11, 10, 5, 14, 2, 7, 12],
        [7, 13, 13, 8, 14, 11, 3, 5, 0, 6, 6, 15, 9, 0, 10, 3, 1, 4, 2, 7, 8, 2, 5, 12, 11, 1, 12, 10, 4, 14, 15, 9, 10, 3, 6, 15, 9, 0, 0, 6, 12, 10, 11, 10, 7, 13, 13, 8, 15, 9, 1, 4, 3, 5, 14, 11, 5, 12, 2, 7, 8, 2, 4, 14],
        [2, 14, 12, 11, 4, 2, 1, 12, 7, 4, 10, 7, 11, 13, 6, 1, 8, 5, 5, 0, 3, 15, 15, 10, 13, 3, 0, 9, 14, 8, 9, 6, 4, 11, 2, 8, 1, 12, 11, 7, 10, 1, 13, 14, 7, 2, 8, 13, 15, 6, 9, 15, 12, 0, 5, 9, 6, 10, 3, 4, 0, 5, 14, 3],
        [12, 10, 1, 15, 10, 4, 15, 2, 9, 7, 2, 12, 6, 9, 8, 5, 0, 6, 13, 1, 3, 13, 4, 14, 14, 0, 7, 11, 5, 3, 11, 8, 9, 4, 14, 3, 15, 2, 5, 12, 2, 9, 8, 5, 12, 15, 3, 10, 7, 11, 0, 14, 4, 1, 10, 7, 1, 6, 13, 0, 11, 8, 6, 13],
        [4, 13, 11, 0, 2, 11, 14, 7, 15, 4, 0, 9, 8, 1, 13, 10, 3, 14, 12, 3, 9, 5, 7, 12, 5, 2, 10, 15, 6, 8, 1, 6, 1, 6, 4, 11, 11, 13, 13, 8, 12, 1, 3, 4, 7, 10, 14, 7, 10, 9, 15, 5, 6, 0, 8, 15, 0, 14, 5, 2, 9, 3, 2, 12],
        [13, 1, 2, 15, 8, 13, 4, 8, 6, 10, 15, 3, 11, 7, 1, 4, 10, 12, 9, 5, 3, 6, 14, 11, 5, 0, 0, 14, 12, 9, 7, 2, 7, 2, 11, 1, 4, 14, 1, 7, 9, 4, 12, 10, 14, 8, 2, 13, 0, 15, 6, 12, 10, 9, 13, 0, 15, 3, 3, 5, 5, 6, 8, 11],
    ]
    private static let p_box: [Int] = [15, 6, 19, 20, 28, 11, 27, 16, 0, 14, 22, 25, 4, 17, 30, 9, 1, 7, 23, 13, 31, 26, 2, 8, 18, 12, 29, 5, 21, 10, 3, 24]
    private static let ip: [Int] = [57, 49, 41, 33, 25, 17, 9, 1, 59, 51, 43, 35, 27, 19, 11, 3, 61, 53, 45, 37, 29, 21, 13, 5, 63, 55, 47, 39, 31, 23, 15, 7, 56, 48, 40, 32, 24, 16, 8, 0, 58, 50, 42, 34, 26, 18, 10, 2, 60, 52, 44, 36, 28, 20, 12, 4, 62, 54, 46, 38, 30, 22, 14, 6]
    private static let ip_inv: [Int] = [39, 7, 47, 15, 55, 23, 63, 31, 38, 6, 46, 14, 54, 22, 62, 30, 37, 5, 45, 13, 53, 21, 61, 29, 36, 4, 44, 12, 52, 20, 60, 28, 35, 3, 43, 11, 51, 19, 59, 27, 34, 2, 42, 10, 50, 18, 58, 26, 33, 1, 41, 9, 49, 17, 57, 25, 32, 0, 40, 8, 48, 16, 56, 24]
    private static let key_permutation_table: [Int] = [56, 48, 40, 32, 24, 16, 8, 0, 57, 49, 41, 33, 25, 17, 9, 1, 58, 50, 42, 34, 26, 18, 10, 2, 59, 51, 43, 35, 62, 54, 46, 38, 30, 22, 14, 6, 61, 53, 45, 37, 29, 21, 13, 5, 60, 52, 44, 36, 28, 20, 12, 4, 27, 19, 11, 3]
    private static let key_compression: [Int] = [13, 16, 10, 23, 0, 4, 2, 27, 14, 5, 20, 9, 22, 18, 11, 3, 25, 7, 15, 6, 26, 19, 12, 1, 45, 56, 35, 41, 51, 59, 34, 44, 55, 49, 37, 52, 48, 53, 43, 60, 38, 57, 50, 46, 54, 40, 33, 36]
    private static let key_expansion: [Int] = [31, 0, 1, 2, 3, 4, 3, 4, 5, 6, 7, 8, 7, 8, 9, 10, 11, 12, 11, 12, 13, 14, 15, 16, 15, 16, 17, 18, 19, 20, 19, 20, 21, 22, 23, 24, 23, 24, 25, 26, 27, 28, 27, 28, 29, 30, 31, 0]

    private static func bit(_ index: Int) -> UInt64 {
        UInt64(1) << (index < 32 ? 31 - index : 95 - index)
    }
    private static func map(_ value: UInt64, _ table: [Int]) -> UInt64 {
        let midpoint = table.count / 2
        var low: UInt32 = 0, high: UInt32 = 0
        for (index, source) in table.enumerated() where value & bit(source) != 0 {
            if index < midpoint { low |= UInt32(1) << (31 - index) }
            else { high |= UInt32(1) << (31 - (index - midpoint)) }
        }
        return UInt64(high) << 32 | UInt64(low)
    }
    private static func keys(_ key: [UInt8], encrypt: Bool) -> [UInt64] {
        let value = key.enumerated().reduce(UInt64(0)) { $0 | UInt64($1.element) << ($1.offset * 8) }
        let permuted = map(value, key_permutation_table)
        var c = UInt32(truncatingIfNeeded: permuted), d = UInt32(truncatingIfNeeded: permuted >> 32)
        var schedule = [UInt64](repeating: 0, count: 16)
        for (index, shift) in key_rnd_shifts.enumerated() {
            c = (c << shift) | ((c >> (28 - shift)) & 0xfffffff0)
            d = (d << shift) | ((d >> (28 - shift)) & 0xfffffff0)
            schedule[encrypt ? index : 15 - index] = map(UInt64(d) << 32 | UInt64(c), key_compression)
        }
        return schedule
    }
    static func transform(_ input: [UInt8], key: [UInt8], encrypt: Bool) -> [UInt8]? {
        guard key.count == 8, input.count % 8 == 0 else { return nil }
        let schedule = keys(key, encrypt: encrypt)
        var output = [UInt8](); output.reserveCapacity(input.count)
        for offset in stride(from: 0, to: input.count, by: 8) {
            let value = (0..<8).reduce(UInt64(0)) { $0 | UInt64(input[offset + $1]) << ($1 * 8) }
            var state = map(value, ip)
            for key in schedule {
                let hi = UInt32(truncatingIfNeeded: state >> 32), lo = UInt32(truncatingIfNeeded: state)
                let expanded = map(UInt64(hi) << 32 | UInt64(hi), key_expansion) ^ key
                var substituted: UInt32 = 0
                for (index, shift) in large_state_shifts.enumerated() {
                    substituted = substituted << 4 | UInt32(sboxes[index][Int((expanded >> shift) & 63)])
                }
                var permuted: UInt32 = 0
                for (index, source) in p_box.enumerated() where UInt64(substituted) & bit(source) != 0 {
                    permuted |= UInt32(1) << (31 - index)
                }
                state = UInt64(permuted ^ lo) << 32 | UInt64(hi)
            }
            state = map((state >> 32) | (state << 32), ip_inv)
            for index in 0..<8 { output.append(UInt8(truncatingIfNeeded: state >> (index * 8))) }
        }
        return output
    }
}
