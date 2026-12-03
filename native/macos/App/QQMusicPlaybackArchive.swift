import Foundation
import CoreFoundation

struct QQMusicPlaybackEntry: Equatable {
    let songID: String
    let mediaPath: String
    let track: QQMusicLyricsTrack
}

/// Reads only an already supplied PlayingList.archive property-list graph. No
/// archived classes are instantiated, and no player, file or process is queried.
/// LastPlayingIndex and all title-based searches are deliberately unused.
enum QQMusicPlaybackArchive {
    static let maximumArchiveBytes = 16 * 1024 * 1024
    static let maximumObjects = 200_000
    static let maximumEntries = 10_000
    static let maximumPathBytes = 4096
    static let maximumOpenPaths = 64

    enum Failure: Error {
        case invalidSize, invalidArchive, invalidReference, referenceCycle, invalidShape, limitExceeded
    }

    static func entries(from data: Data) throws -> [QQMusicPlaybackEntry] {
        guard !data.isEmpty, data.count <= maximumArchiveBytes else { throw Failure.invalidSize }
        guard data.starts(with: Data("bplist00".utf8)),
              let archive = (try? PropertyListSerialization.propertyList(from: data, format: nil)) as? [String: Any],
              archive.count == 4, archive["$archiver"] as? String == "NSKeyedArchiver",
              exactInteger(archive["$version"]) == "100000",
              let objects = archive["$objects"] as? [Any], objects.count >= 2,
              objects.count <= maximumObjects, objects[0] as? String == "$null",
              let top = archive["$top"] as? [String: Any], top.count <= 32,
              let rootReference = top["PlayingList"] else { throw Failure.invalidArchive }
        var graph = Graph(objects: objects)
        // The root must be a real binary-plist UID, never a CF$UID dictionary.
        guard try graph.reference(rootReference) != nil,
              let root = try graph.resolve(rootReference),
              let rootFields = root.value as? [String: Any],
              try graph.className(root) == "ListBase" else { throw Failure.invalidShape }
        guard let list = rootFields["ListData"] else { throw Failure.invalidShape }
        var arrays = [try graph.array(list, ancestors: root.ancestors)]
        if let extra = rootFields["exListData"], let value = try graph.resolve(extra, ancestors: root.ancestors) {
            arrays.append(try graph.arrayNode(value))
        }
        guard arrays.reduce(0, { $0 + $1.values.count }) <= maximumEntries else { throw Failure.limitExceeded }
        var result: [QQMusicPlaybackEntry] = []
        for array in arrays {
            for reference in array.values {
                guard try graph.reference(reference) != nil,
                      let node = try graph.resolve(reference, ancestors: array.ancestors),
                      let fields = node.value as? [String: Any],
                      try graph.className(node) == "SongInfo" else { throw Failure.invalidShape }
                // Read only the explicitly observed download path. songPath has
                // different semantics and must not become an identity fallback.
                let idNode = try graph.resolve(fields["songId"], ancestors: node.ancestors)
                let durationNode = try graph.resolve(fields["song_Duration"], ancestors: node.ancestors)
                guard let songID = exactInteger(idNode?.value),
                      let mediaPath = try graph.string(fields["downLoadFilepath"], ancestors: node.ancestors),
                      validPath(mediaPath),
                      let title = try graph.string(fields["songName"], ancestors: node.ancestors), !title.isEmpty,
                      let artist = try graph.namedInfo(fields["singerInfo"], kind: "SingerInfo", ancestors: node.ancestors),
                      let album = try graph.namedInfo(fields["albumInfo"], kind: "AlbumInfo", ancestors: node.ancestors),
                      let milliseconds = durationMilliseconds(durationNode?.value) else { continue }
                result.append(QQMusicPlaybackEntry(songID: songID, mediaPath: mediaPath,
                    track: QQMusicLyricsTrack(title: title, artist: artist, album: album,
                                              durationMilliseconds: milliseconds)))
            }
        }
        return result
    }

    /// Identify by the exact currently open read path first, reject ambiguity,
    /// then corroborate the direct source's metadata. Descriptions alone can
    /// never select a song or rescue a mismatching path.
    static func select(entries: [QQMusicPlaybackEntry], openReadPaths: Set<String>,
                       expected: QQMusicLyricsTrack) -> QQMusicPlaybackEntry? {
        guard entries.count <= maximumEntries, !openReadPaths.isEmpty,
              openReadPaths.count <= maximumOpenPaths,
              validText(expected.title), !expected.title.isEmpty,
              validText(expected.artist), validText(expected.album),
              (1...QQMusicLyricsProtocol.maxTrackMilliseconds).contains(expected.durationMilliseconds) else { return nil }
        var matching: [QQMusicPlaybackEntry] = []
        for entry in entries where validPath(entry.mediaPath) && exactIntegerString(entry.songID) {
            // String equality can canonically fold Unicode. Identity uses the
            // exact bytes supplied by QQ and the independently observed FD.
            if openReadPaths.contains(where: { $0.utf8.elementsEqual(entry.mediaPath.utf8) }),
               !matching.contains(entry) { matching.append(entry) }
            if matching.count > 1 { return nil }
        }
        guard let entry = matching.first, entry.track.title == expected.title,
              entry.track.artist == expected.artist, entry.track.album == expected.album,
              (1...QQMusicLyricsProtocol.maxTrackMilliseconds).contains(entry.track.durationMilliseconds),
              abs(entry.track.durationMilliseconds - expected.durationMilliseconds) <= 2000 else { return nil }
        return entry
    }

    private static func validPath(_ path: String) -> Bool {
        guard !path.isEmpty, path.utf8.count <= maximumPathBytes, path.first == "/",
              !path.unicodeScalars.contains(where: CharacterSet.controlCharacters.contains) else { return false }
        let parts = path.split(separator: "/", omittingEmptySubsequences: false)
        return parts.count > 1 && parts.dropFirst().allSatisfy { !$0.isEmpty && $0 != "." && $0 != ".." }
    }

    private static func validText(_ value: String) -> Bool {
        value.utf8.count <= 4096 && !value.unicodeScalars.contains(where: CharacterSet.controlCharacters.contains)
    }

    private static func exactIntegerString(_ text: String) -> Bool {
        (1...19).contains(text.utf8.count) && text.utf8.first != 48 &&
            text.utf8.allSatisfy { (48...57).contains($0) } && (Int64(text) ?? 0) > 0
    }

    private static func exactInteger(_ value: Any?) -> String? {
        guard let number = value as? NSNumber, CFGetTypeID(number) != CFBooleanGetTypeID(),
              ["q", "Q", "l", "L", "i", "I", "s", "S", "c", "C"].contains(String(cString: number.objCType)) else { return nil }
        let text = number.stringValue
        return exactIntegerString(text) ? text : nil
    }

    private static func durationMilliseconds(_ value: Any?) -> Int64? {
        guard let number = value as? NSNumber, CFGetTypeID(number) != CFBooleanGetTypeID() else { return nil }
        let seconds = number.doubleValue
        guard seconds.isFinite, seconds > 0, seconds <= 86400 else { return nil }
        let milliseconds = Int64((seconds * 1000).rounded())
        return milliseconds > 0 ? milliseconds : nil
    }

    private struct Node {
        let value: Any
        let ancestors: Set<Int>
    }
    private struct ArrayNode {
        let values: [Any]
        let ancestors: Set<Int>
    }
    private struct Graph {
        let objects: [Any]
        private var steps = 0
        private var cachedReferences: [ObjectIdentifier: Int] = [:]
        init(objects: [Any]) { self.objects = objects }

        mutating func reference(_ raw: Any) throws -> Int? {
            // PropertyListSerialization returns real UID objects as an opaque
            // Foundation value. Ordinary dictionaries (including CF$UID),
            // numbers, strings and other public plist values are not references.
            guard !(raw is NSDictionary), !(raw is NSArray), !(raw is NSString),
                  !(raw is NSNumber), !(raw is NSData), !(raw is NSDate) else { return nil }
            let identity = ObjectIdentifier(raw as AnyObject)
            if let known = cachedReferences[identity] { return known }
            guard let xml = try? PropertyListSerialization.data(fromPropertyList: ["reference": raw], format: .xml, options: 0),
                  xml.count <= 2048, let text = String(data: xml, encoding: .utf8),
                  let match = Self.referencePattern.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)),
                  let range = Range(match.range(at: 1), in: text), let index = Int(text[range]),
                  objects.indices.contains(index) else { throw Failure.invalidReference }
            cachedReferences[identity] = index
            return index
        }

        mutating func resolve(_ value: Any?, ancestors: Set<Int> = []) throws -> Node? {
            guard var raw = value else { return nil }
            var seen = ancestors
            for _ in 0..<32 {
                steps += 1
                guard steps <= 500_000 else { throw Failure.limitExceeded }
                guard let index = try reference(raw) else { return Node(value: raw, ancestors: seen) }
                guard !seen.contains(index) else { throw Failure.referenceCycle }
                if index == 0 { return nil }
                seen.insert(index); raw = objects[index]
            }
            throw Failure.limitExceeded
        }

        mutating func className(_ node: Node) throws -> String? {
            guard let fields = node.value as? [String: Any],
                  let reference = fields["$class"], try self.reference(reference) != nil,
                  let type = try resolve(reference, ancestors: node.ancestors),
                  let description = type.value as? [String: Any],
                  description.count <= 4, let name = description["$classname"] as? String,
                  name.utf8.count <= 128,
                  let hierarchy = description["$classes"] as? [String], !hierarchy.isEmpty,
                  hierarchy.count <= 16, hierarchy.allSatisfy({ $0.utf8.count <= 128 }) else { return nil }
            return name
        }

        mutating func array(_ reference: Any, ancestors: Set<Int>) throws -> ArrayNode {
            guard try self.reference(reference) != nil,
                  let node = try resolve(reference, ancestors: ancestors) else { throw Failure.invalidShape }
            return try arrayNode(node)
        }

        mutating func arrayNode(_ node: Node) throws -> ArrayNode {
            guard let fields = node.value as? [String: Any], fields.count <= 3,
                  let name = try className(node), ["NSArray", "NSMutableArray"].contains(name),
                  let list = try resolve(fields["NS.objects"], ancestors: node.ancestors),
                  let values = list.value as? [Any], values.count <= maximumEntries else { throw Failure.invalidShape }
            return ArrayNode(values: values, ancestors: list.ancestors)
        }

        mutating func string(_ value: Any?, ancestors: Set<Int>) throws -> String? {
            guard let node = try resolve(value, ancestors: ancestors) else { return nil }
            if let text = node.value as? String { return validText(text) ? text : nil }
            // QQ also archives NSMutableString for a small number of fields.
            guard let fields = node.value as? [String: Any], fields.count == 2,
                  let name = try className(node), ["NSString", "NSMutableString"].contains(name),
                  let content = try resolve(fields["NS.string"], ancestors: node.ancestors),
                  let text = content.value as? String, validText(text) else { return nil }
            return text
        }

        mutating func namedInfo(_ value: Any?, kind: String, ancestors: Set<Int>) throws -> String? {
            guard let node = try resolve(value, ancestors: ancestors),
                  let fields = node.value as? [String: Any], try className(node) == kind else { return nil }
            return try string(fields["name"], ancestors: node.ancestors)
        }

        private static let referencePattern = try! NSRegularExpression(pattern:
            #"(?s)\A<\?xml[^>]*\?>\s*<!DOCTYPE plist[^>]*>\s*<plist version="1.0">\s*<dict>\s*<key>reference</key>\s*<dict>\s*<key>CF\$UID</key>\s*<integer>([0-9]+)</integer>\s*</dict>\s*</dict>\s*</plist>\s*\z"#)
    }
}
