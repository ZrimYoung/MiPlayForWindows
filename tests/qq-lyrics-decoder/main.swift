import Foundation

// Synthetic text only. Does not inspect QQ Music, the filesystem outside this
// fixture, player state or network services.
var checks = 0
func check(_ condition: @autoclosure () -> Bool, _ description: String) {
    checks += 1
    guard condition() else { fatalError("Check failed: \(description)") }
}
let fixtureURL = URL(fileURLWithPath: CommandLine.arguments[1])
let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: fixtureURL)) as! [String: Any]
let hex = fixture["hex"] as! String
let duration = fixture["duration"] as! Double
let xml = fixture["xml"] as! String
let document = QQMusicQRCDecoder.decode(hex: hex, duration: duration)
check(document != nil, "QQ hex -> special DES -> zlib -> QRC")
check(document?.lines.count == fixture["lineCount"] as? Int, "line count")
check(document?.lines.reduce(0, { $0 + $1.words.count }) == fixture["wordCount"] as? Int, "word count")
check(document?.lrc == fixture["expectedLRC"] as? String, "line times, Unicode and whitespace retained")
check(document?.lines.first?.words.map(\.startMilliseconds) == [1000, 1500, 2000], "word timestamps retained")
check(document?.lines.first?.words.map(\.durationMilliseconds) == [500, 500, 1000], "word durations retained")
check(QQMusicQRCDecoder.decode(hex: hex.uppercased(), duration: duration) == document, "uppercase hex")

func bytes(_ hex: String) -> [UInt8] {
    stride(from: 0, to: hex.count, by: 2).map { index in
        let start = hex.index(hex.startIndex, offsetBy: index)
        return UInt8(hex[start..<hex.index(start, offsetBy: 2)], radix: 16)!
    }
}
let vector = fixture["desVector"] as! [String: String]
let key = Array(vector["key"]!.utf8)
let cipher = bytes(vector["cipherHex"]!), plain = bytes(vector["plainHex"]!)
// Independent published expected values, not just our own round-trip test.
check(QQMusicDES.transform(cipher, key: key, encrypt: false) == plain, "upstream known DES decrypt vector")
check(QQMusicDES.transform(plain, key: key, encrypt: true) == cipher, "upstream known DES encrypt vector")
check(QQMusicDES.transform([1], key: key, encrypt: false) == nil, "unaligned DES input")
check(QQMusicDES.transform(cipher, key: [1], encrypt: false) == nil, "wrong key size")
check(QQMusicQRCDecoder.decode(hex: "", duration: duration) == nil, "empty ciphertext")
check(QQMusicQRCDecoder.decode(hex: String(hex.dropLast()), duration: duration) == nil, "odd hex length")
check(QQMusicQRCDecoder.decode(hex: String(repeating: "z", count: 16), duration: duration) == nil, "invalid hex")
check(QQMusicQRCDecoder.decode(hex: String(repeating: "a", count: 16), duration: duration) == nil, "wrong encrypted payload")
check(QQMusicQRCDecoder.decode(hex: String(repeating: "a", count: QQMusicQRCDecoder.maximumCiphertextBytes * 2 + 16), duration: duration) == nil, "ciphertext upper bound")
check(QQMusicQRCDecoder.decode(hex: fixture["inflationLimitHex"] as! String, duration: duration) == nil, "zlib inflation upper bound")
check(QQMusicQRCDecoder.decode(hex: hex, duration: .nan) == nil, "NaN track length")
check(QQMusicQRCDecoder.decode(hex: hex, duration: -1) == nil, "negative track length")
check(QQMusicQRCDecoder.decode(hex: hex, duration: 1) == nil, "timestamps beyond verified duration")

func parse(_ text: String, duration: Double = 10) -> QQMusicQRCDecoder.Document? {
    QQMusicQRCDecoder.parseXML(Data(text.utf8), duration: duration)
}
check(parse(xml) == document, "direct XML decode agrees with encrypted fixture")
check(parse(xml.replacingOccurrences(of: "&#10;", with: "\n")) == document, "literal XML attribute newlines retained")
check(parse(xml.replacingOccurrences(of: "&#10;", with: "\r\n")) == document, "literal XML attribute CRLF retained")
let payloadStart = xml.range(of: "<Lyric_1")!.lowerBound
let payloadEnd = xml.range(of: "/></LyricInfo>")!.lowerBound
let payload = String(xml[payloadStart..<payloadEnd]) + "/>"
check(parse(payload) == document, "documented single Lyric_1 root accepted")
check(parse(xml.replacingOccurrences(of: "<LyricInfo", with: "<QrcHeadInfo SaveTime=\"0\" Version=\"100\"/><LyricInfo")) == document, "usual optional QRC header accepted")
check(parse(xml.replacingOccurrences(of: " LyricCount=\"1\"", with: "")) == document, "optional count declaration")
check(parse("<other>" + payload + "</other>") == nil, "unrelated XML root rejected")
check(parse("<QrcInfos>" + payload + "</QrcInfos>") == nil, "missing LyricInfo envelope rejected")
check(parse("<QrcInfos><other>" + payload + "</other></QrcInfos>") == nil, "nested payload rejected")
check(parse(xml.replacingOccurrences(of: "LyricCount=\"1\"", with: "LyricCount=\"2\"")) == nil, "multiple declared payloads rejected")
check(parse(xml.replacingOccurrences(of: "LyricType=\"1\"", with: "LyricType=\"2\"")) == nil, "unsupported lyric type rejected")
check(parse(xml.replacingOccurrences(of: " LyricType=\"1\"", with: "")) == nil, "missing lyric type rejected")
check(parse(xml.replacingOccurrences(of: "</LyricInfo>", with: payload + "</LyricInfo>")) == nil, "duplicate timed payload rejected")
check(parse(xml.replacingOccurrences(of: "</QrcInfos>", with: "<LyricInfo/>" + "</QrcInfos>")) == nil, "duplicate lyric container rejected")
check(parse(xml + payload) == nil, "multiple XML roots rejected")
check(parse(xml.replacingOccurrences(of: "<QrcInfos>", with: "<QrcInfos>unrelated text")) == nil, "mixed XML text rejected")
check(parse(xml.replacingOccurrences(of: "<LyricInfo", with: "<QrcHeadInfo/><QrcHeadInfo/><LyricInfo")) == nil, "duplicate header rejected")
check(parse(payload.replacingOccurrences(of: "/>", with: "><other/></Lyric_1>")) == nil, "payload element children rejected")
check(parse(xml.replacingOccurrences(of: "[4000,1000]", with: "[500,1000]")) == nil, "nonmonotonic line time")
check(parse(xml.replacingOccurrences(of: "(2000,1000)", with: "(2000,999999999)")) == nil, "word exceeds verified track")
let heldSyllable = parse(xml.replacingOccurrences(of: "(2000,1000)", with: "(2000,1200)"))
check(heldSyllable?.lines.first?.words.last?.durationMilliseconds == 1200,
      "preserve original held syllable ending beyond declared line")
check(heldSyllable?.lines.first?.durationMilliseconds == 2000 && heldSyllable?.lrc == document?.lrc,
      "held syllable does not invent line timing or alter forwarded line timestamps")

func withOffset(_ header: String, afterRows: Bool = false, source: String = xml) -> String {
    if afterRows {
        return source.replacingOccurrences(of: "\"/></LyricInfo>", with: "&#10;" + header + "\"/></LyricInfo>")
    }
    return source.replacingOccurrences(of: "LyricContent=\"", with: "LyricContent=\"" + header + "&#10;")
}
let positiveOffset = parse(withOffset("[offset:+250]"))
let negativeOffset = parse(withOffset("[offset:-250]"))
check(positiveOffset?.lines.map(\.startMilliseconds) == [750, 3750],
      "positive explicit offset is subtracted from every line")
check(positiveOffset?.lines.first?.words.map(\.startMilliseconds) == [750, 1250, 1750],
      "positive explicit offset is subtracted from every real word")
check(negativeOffset?.lines.map(\.startMilliseconds) == [1250, 4250] &&
      negativeOffset?.lines.first?.words.map(\.startMilliseconds) == [1250, 1750, 2250],
      "negative explicit offset delays line and word times")
check(positiveOffset?.lines.map(\.durationMilliseconds) == document?.lines.map(\.durationMilliseconds) &&
      positiveOffset?.lines.flatMap(\.words).map(\.durationMilliseconds) == document?.lines.flatMap(\.words).map(\.durationMilliseconds),
      "explicit offset preserves original line and word durations")
check(positiveOffset?.lines.map(\.text) == document?.lines.map(\.text) &&
      parse(xml) == document && document?.lines.first?.words.map(\.startMilliseconds) == [1000, 1500, 2000],
      "offset adjustment does not rewrite original text or unadjusted timestamps")
check(parse(withOffset("[offset:0]")) == document && parse(withOffset("[offset:-0]")) == document,
      "zero offset and absent offset remain equivalent")
check(parse(withOffset("[OFFSET:250]")) == positiveOffset,
      "QQ case-insensitive offset tag")
check(parse(withOffset("[offset:250]", afterRows: true)) == positiveOffset,
      "explicit offset after rows applies consistently to the whole document")
check(parse(withOffset("[offset:250]&#10;[offset:250]")) == nil &&
      parse(withOffset("[offset:250]&#10;[OFFSET:-250]")) == nil,
      "duplicate offsets rejected even when equal or differently cased")
for value in ["", "+", "-", "1.5", "1e3", "250ms", " 250", "250 ", "++250", "--250", "1:2", "１２", "999999999999999999999999999999"] {
    check(parse(withOffset("[offset:\(value)]")) == nil, "invalid integer offset rejected: \(value)")
}
check(parse(withOffset("[offset:\(Int.max)]")) == nil &&
      parse(withOffset("[offset:\(Int.min)]")) == nil,
      "machine integer extrema rejected without overflow")
check(parse(withOffset("[offset:12001]")) == nil && parse(withOffset("[offset:-12001]")) == nil,
      "offset magnitude beyond verified track plus two seconds rejected")
check(parse(withOffset("[offset:1001]")) == nil,
      "negative adjusted line time rejected without clamping")
let negativeWord = "<Lyric_1 LyricType=\"1\" LyricContent=\"[offset:1500]&#10;[2000,2000]Synthetic(1000,100)\"/>"
check(parse(negativeWord) == nil, "negative adjusted word time rejected without clamping")
check(parse(withOffset("[offset:-8000]")) == nil,
      "adjusted line end beyond verified track plus two seconds rejected")
let shiftedHeld = parse(withOffset("[offset:250]", source: xml.replacingOccurrences(of: "(2000,1000)", with: "(2000,1200)")))
check(shiftedHeld?.lines.first?.words.last?.startMilliseconds == 1750 &&
      shiftedHeld?.lines.first?.words.last?.durationMilliseconds == 1200,
      "offset preserves held syllable end beyond declared line")
let correctedTimeline = "<Lyric_1 LyricType=\"1\" LyricContent=\"[offset:1000]&#10;[12000,1000]Synthetic(12000,1000)\"/>"
check(parse(correctedTimeline)?.lines.first?.startMilliseconds == 11000,
      "verified timeline bounds are checked after explicit adjustment")
let excessiveHeld = xml.replacingOccurrences(of: "(2000,1000)", with: "(2000,10000)")
check(parse(withOffset("[offset:-1]", source: excessiveHeld)) == nil,
      "adjusted held word still obeys track plus two seconds protection")
check(parse(xml.replacingOccurrences(of: "(1500,500)", with: "(500,500)")) == nil, "word precedes line")
check(parse(xml.replacingOccurrences(of: "(2000,1000)", with: "")) == nil, "untimed trailing word")
check(parse(xml.replacingOccurrences(of: "Lyric_1", with: "Lyric_2")) == nil, "ambiguous or unsupported lyric payload")
check(parse("<!DOCTYPE x [<!ENTITY secret SYSTEM 'file:///etc/passwd'>]>" + xml) == nil, "external entity disabled")
check(parse("<!DOCTYPE x [<!ENTITY x 'expanded'>]>" + xml) == nil, "internal entity disabled")
check(parse("<bad>") == nil, "malformed XML")
check(parse("<QrcInfos/>") == nil, "missing timed content")
check(QQMusicQRCDecoder.parseXML(Data([0xff]), duration: 10) == nil, "invalid UTF-8")
check(parse(xml, duration: 86401) == nil, "unbounded duration")
print("QQ QRC decoder: \(checks) synthetic checks passed; no player data read")
