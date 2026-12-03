import AppKit
import Darwin

/// Pure, source-generation-local admission policy. Metadata probes are cheap;
/// copying QQ's full cache is separately bounded and never triggered merely by
/// another lyric sentence arriving with unchanged source metadata.
struct QQMusicFullCacheReloadPolicy<Metadata: Equatable> {
    enum State: Equatable { case waiting, unavailable, mismatched, validated, rejected }
    static var minimumInterval: TimeInterval { 3 }
    static var maximumCopies: Int { 8 }
    private(set) var copies = 0
    private(set) var state: State = .waiting
    private(set) var nextProbeAt: TimeInterval = 0
    private(set) var lastCopiedMetadata: Metadata?
    private(set) var scheduledPolls = 0
    private var previouslyValidated = false

    func shouldProbe(at now: TimeInterval, hasLine: Bool) -> Bool {
        hasLine && state != .validated && state != .rejected && copies < Self.maximumCopies && now >= nextProbeAt
    }
    mutating func beganProbe(at now: TimeInterval) { nextProbeAt = now + Self.minimumInterval }
    func shouldCopy(metadata: Metadata) -> Bool {
        guard copies < Self.maximumCopies, state != .rejected else { return false }
        if copies == 0 || lastCopiedMetadata != metadata { return true }
        // Empty/missing/unstable snapshots get three initial attempts even if
        // metadata is unchanged. Thereafter a real file change is required.
        return state == .unavailable && copies < 3
    }
    mutating func beganCopy(metadata: Metadata) {
        copies += 1; lastCopiedMetadata = metadata
    }
    mutating func copyFailed() { state = .unavailable }
    mutating func receivedDocument() { state = .waiting }
    mutating func validated(matches: Bool) {
        guard state != .rejected else { return }
        if matches { previouslyValidated = true; state = .validated }
        else { state = previouslyValidated ? .rejected : .mismatched }
    }
    mutating func takePollDelay(at now: TimeInterval) -> TimeInterval? {
        guard state != .validated, state != .rejected, copies < Self.maximumCopies, scheduledPolls < 12 else { return nil }
        let interval: TimeInterval = scheduledPolls < 6 ? 3 : 30
        scheduledPolls += 1
        return max(interval, nextProbeAt - now)
    }
}

/// Reads a complete lyric document from QQ's own cache after proving the
/// current identity through its open read FD and playback archive. The live
/// notification stream independently confirms the document's word timings.
/// All I/O stays on utility; the main-thread API never waits for a process.
final class QQMusicFullLyrics {
    struct Update: Equatable {
        let track: QQMusicLyricsTrack?
        let sourceKey: String?
        let lyrics: String
        let status: String
    }

    /// Configure and consume on the main thread, like NowPlayingMonitor.
    var onUpdate: ((Update) -> Void)?

    private let worker = DispatchQueue(label: "MiPlay.qq-full-lyrics", qos: .utility)
    private let lifetime = NSLock()
    private var epoch: UInt64 = 0
    private var lineRevision: UInt64 = 0
    private var publication: UInt64 = 0
    private var desired: Input?
    private var pending = false
    private var cancellableOperation: Operation?
    // Delivery deduplication belongs to main, and includes the source epoch.
    private var lastDelivered: Update?
    private var lastDeliveredEpoch: UInt64?

    // Everything below is confined to worker.
    private var appliedEpoch: UInt64?
    private var operation: Operation?
    private var boundEntry: QQMusicPlaybackEntry?
    private var document: QQMusicFullCache.Document?
    private var documentWasValidated = false
    private var cacheReload = QQMusicFullCacheReloadPolicy<CacheMetadata>()
    private var discoveryAttempts = 0
    private var nextRetry: TimeInterval = 0
    private var retry: DispatchWorkItem?
    private var archiveCache: ArchiveCache?

    func refresh(expected: QQMusicLyricsTrack?, sourceKey: String?, line: QQMusicLyricsLine?) {
        guard let expected, Self.valid(expected), let sourceKey, !sourceKey.isEmpty,
              sourceKey.utf8.count <= 1024,
              !sourceKey.unicodeScalars.contains(where: CharacterSet.controlCharacters.contains) else {
            reset(); return
        }
        let input = Input(track: expected, sourceKey: sourceKey, line: line)
        lifetime.lock()
        let changed = desired.map { !Self.sameTrack($0.track, expected) || $0.sourceKey != sourceKey } ?? true
        var old: Operation?
        if changed {
            epoch &+= 1; publication &+= 1
            old = cancellableOperation; cancellableOperation = nil
        }
        if changed || !Self.sameLine(desired?.line, line) { lineRevision &+= 1 }
        desired = input
        let shouldEnqueue = !pending
        if shouldEnqueue { pending = true }
        lifetime.unlock()
        old?.cancel()
        if shouldEnqueue { enqueue() }
    }

    /// Invalidate all callbacks before queueing cleanup. This immediately stops
    /// our own lsof child, even if the worker is still reading/parsing a file.
    func reset() {
        lifetime.lock()
        guard desired != nil || cancellableOperation != nil else { lifetime.unlock(); return }
        epoch &+= 1; lineRevision &+= 1; publication &+= 1
        desired = nil
        let old = cancellableOperation
        cancellableOperation = nil
        let shouldEnqueue = !pending
        if shouldEnqueue { pending = true }
        lifetime.unlock()
        old?.cancel()
        if shouldEnqueue { enqueue() }
    }

    deinit {
        lifetime.lock()
        let old = cancellableOperation
        cancellableOperation = nil
        lifetime.unlock()
        old?.cancel(); retry?.cancel()
    }

    private struct Input {
        let track: QQMusicLyricsTrack
        let sourceKey: String
        let line: QQMusicLyricsLine?
    }
    private struct Snapshot {
        let epoch: UInt64
        let revision: UInt64
        let input: Input?
    }

    private func enqueue() {
        worker.async { [weak self] in self?.processLatest() }
    }

    private func snapshot(_ request: UInt64? = nil) -> Snapshot? {
        lifetime.lock(); defer { lifetime.unlock() }
        guard request == nil || request == epoch else { return nil }
        return Snapshot(epoch: epoch, revision: lineRevision, input: desired)
    }

    private func processLatest() {
        lifetime.lock()
        pending = false
        let current = Snapshot(epoch: epoch, revision: lineRevision, input: desired)
        lifetime.unlock()
        if appliedEpoch != current.epoch {
            operation?.cancel(); operation = nil
            retry?.cancel(); retry = nil
            boundEntry = nil; document = nil
            documentWasValidated = false
            cacheReload = QQMusicFullCacheReloadPolicy<CacheMetadata>()
            discoveryAttempts = 0; nextRetry = 0
            appliedEpoch = current.epoch
        }
        guard let input = current.input else {
            archiveCache = nil
            publish(Update(track: nil, sourceKey: nil, lyrics: "", status: ""), snapshot: current)
            return
        }
        if cacheReload.state == .rejected {
            publish(input, lyrics: "", status: "QQ 歌词版本已变化，本曲已停止投送歌词", request: current.epoch)
            return
        }
        // A mismatching live line immediately clears forwarding. Keep the same
        // ID and selected document while looking for evidence of a cache update.
        if let document, validate(document, request: current.epoch) { return }
        if cacheReload.state == .rejected { return }
        if boundEntry == nil {
            guard Self.now >= nextRetry, discoveryAttempts < Self.maximumDiscoveryAttempts else { return }
        } else if !cacheReload.shouldProbe(at: Self.now,
                    hasLine: input.line?.words.contains(where: { !$0.text.isEmpty }) == true) {
            if input.line?.words.contains(where: { !$0.text.isEmpty }) == true {
                scheduleCachePoll(request: current.epoch)
            }
            return
        }

        let item = Operation(epoch: current.epoch)
        lifetime.lock()
        guard epoch == item.epoch, desired != nil else { lifetime.unlock(); return }
        cancellableOperation = item
        lifetime.unlock()
        operation = item
        defer {
            lifetime.lock()
            if cancellableOperation === item { cancellableOperation = nil }
            lifetime.unlock()
            if operation === item { operation = nil }
        }
        if boundEntry == nil {
            publish(input, lyrics: "", status: "正在确认 QQ 当前歌曲", request: item.epoch)
            discoveryAttempts += 1
            guard let application = Self.verifiedApplication(), !item.cancelled,
                  let paths = Self.openAudioReadPaths(application: application, operation: item),
                  !item.cancelled else {
                failedDiscovery(item, status: "暂时无法确认 QQ 当前歌曲，整首歌词不可用"); return
            }
            do {
                let entries = try playbackEntries(operation: item)
                guard !item.cancelled, snapshot(item.epoch) != nil,
                      Self.sameApplication(application),
                      let entry = QQMusicPlaybackArchive.select(entries: entries,
                          openReadPaths: paths, expected: input.track) else {
                    failedDiscovery(item, status: "QQ 当前歌曲尚无唯一文件关联，整首歌词不可用"); return
                }
                // Pin once per verified live generation, even after QQ closes
                // its short-lived audio FD or prefetches a different song.
                boundEntry = entry
                retry?.cancel(); retry = nil
            } catch {
                failedDiscovery(item, status: Self.isPermissionDenied(error) ? Self.permissionStatus :
                    "QQ 播放信息暂不可读，整首歌词不可用"); return
            }
        }
        guard !item.cancelled, let latest = snapshot(item.epoch), let ready = latest.input,
              let entry = boundEntry else { return }
        // File association is captured early. A cache copy still requires a
        // fresh nonempty live sentence and must not spend its budget before it.
        guard ready.line?.words.contains(where: { !$0.text.isEmpty }) == true else {
            publish(ready, lyrics: "", status: "已确认 QQ 歌曲，等待歌词加载", request: item.epoch)
            return
        }
        guard cacheReload.shouldProbe(at: Self.now, hasLine: true) else {
            scheduleCachePoll(request: item.epoch); return
        }
        cacheReload.beganProbe(at: Self.now)
        do {
            let metadata = try Self.cacheMetadata()
            guard !item.cancelled, snapshot(item.epoch) != nil else { return }
            guard cacheReload.shouldCopy(metadata: metadata) else {
                scheduleCachePoll(request: item.epoch); return
            }
            // A successful stat does not prove read permission. Open sources
            // read-only before spending a copy attempt; no audio is opened.
            try Self.checkCacheReadable(metadata: metadata)
            guard !item.cancelled, snapshot(item.epoch) != nil else { return }
            cacheReload.beganCopy(metadata: metadata)
            publish(ready, lyrics: "", status: "正在读取 QQ 整首歌词", request: item.epoch)
            let result = try QQMusicFullCache.read(databasePath: Self.databasePath,
                songID: entry.songID, durationMilliseconds: ready.track.durationMilliseconds)
            guard !item.cancelled, snapshot(item.epoch) != nil else { return }
            document = result
            documentWasValidated = false
            cacheReload.receivedDocument()
            if !validate(result, request: item.epoch) { scheduleCachePoll(request: item.epoch) }
        } catch {
            guard !item.cancelled, let after = snapshot(item.epoch), let expected = after.input else { return }
            cacheReload.copyFailed()
            documentWasValidated = false
            // The snapshot helper deliberately returns generic source errors.
            // Confirm a refusal with our own fresh read-only source operation;
            // never infer it from errno after cleanup or from a missing file.
            var denied = Self.isPermissionDenied(error)
            if !denied {
                do { try Self.checkCacheReadable(metadata: Self.cacheMetadata()) }
                catch { denied = Self.isPermissionDenied(error) }
            }
            publish(Update(track: expected.track, sourceKey: expected.sourceKey, lyrics: "",
                status: denied ? Self.permissionStatus : "QQ 尚无可校验的整首歌词，等待缓存更新"), snapshot: after)
            scheduleCachePoll(request: item.epoch)
        }
    }

    /// Returns true only while forwarding remains independently verified.
    @discardableResult
    private func validate(_ document: QQMusicFullCache.Document, request: UInt64) -> Bool {
        guard let current = snapshot(request), let input = current.input else { return false }
        guard let line = input.line, line.words.contains(where: { !$0.text.isEmpty }) else {
            publish(Update(track: input.track, sourceKey: input.sourceKey,
                lyrics: documentWasValidated ? document.lyrics : "",
                status: documentWasValidated ? "已读取 QQ 整首歌词" : "等待 QQ 实时歌词校验"), snapshot: current)
            return documentWasValidated
        }
        let matches = QQMusicFullCache.matches(line, document: document)
        cacheReload.validated(matches: matches)
        documentWasValidated = matches
        publish(Update(track: input.track, sourceKey: input.sourceKey,
            lyrics: matches ? document.lyrics : "",
            status: matches ? "已读取 QQ 整首歌词" : cacheReload.state == .rejected ?
                "QQ 歌词版本已变化，本曲已停止投送歌词" : "QQ 实时歌词与缓存版本不一致，等待缓存更新"), snapshot: current)
        if matches || cacheReload.state == .rejected { retry?.cancel(); retry = nil }
        return matches
    }

    private func failedDiscovery(_ item: Operation, status: String) {
        guard !item.cancelled, let current = snapshot(item.epoch), let input = current.input else { return }
        let exhausted = discoveryAttempts >= Self.maximumDiscoveryAttempts
        publish(Update(track: input.track, sourceKey: input.sourceKey, lyrics: "", status: status), snapshot: current)
        guard !exhausted else { return }
        let delays: [TimeInterval] = [2, 5, 10, 15]
        let delay = delays[min(max(0, discoveryAttempts - 1), delays.count - 1)]
        nextRetry = Self.now + delay
        retry?.cancel()
        let task = DispatchWorkItem { [weak self] in
            guard let self, self.snapshot(item.epoch)?.input != nil else { return }
            self.retry = nil
            self.processLatest()
        }
        retry = task
        worker.asyncAfter(deadline: .now() + delay, execute: task)
    }

    private func scheduleCachePoll(request: UInt64) {
        guard snapshot(request)?.input != nil, retry == nil,
              let delay = cacheReload.takePollDelay(at: Self.now) else { return }
        let task = DispatchWorkItem { [weak self] in
            guard let self, self.snapshot(request)?.input != nil else { return }
            self.retry = nil
            self.processLatest()
        }
        retry = task
        worker.asyncAfter(deadline: .now() + delay, execute: task)
    }

    private func publish(_ input: Input, lyrics: String, status: String, request: UInt64) {
        guard let current = snapshot(request) else { return }
        publish(Update(track: input.track, sourceKey: input.sourceKey, lyrics: lyrics, status: status), snapshot: current)
    }

    private func publish(_ update: Update, snapshot current: Snapshot) {
        lifetime.lock()
        guard current.epoch == epoch, current.revision == lineRevision else { lifetime.unlock(); return }
        publication &+= 1
        let version = publication
        lifetime.unlock()
        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            self.lifetime.lock()
            let valid = current.epoch == self.epoch && current.revision == self.lineRevision && version == self.publication
            self.lifetime.unlock()
            guard valid, self.lastDeliveredEpoch != current.epoch || self.lastDelivered != update else { return }
            self.lastDelivered = update; self.lastDeliveredEpoch = current.epoch
            self.onUpdate?(update)
        }
    }

    private static let maximumDiscoveryAttempts = 5
    private static var now: TimeInterval { ProcessInfo.processInfo.systemUptime }
    private static var basePath: String {
        FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(
            "Library/Containers/com.tencent.QQMusicMac/Data/Library/Application Support/QQMusicMac", isDirectory: true).path
    }
    private static var archivePath: String { basePath + "/iTemp/PlayingList.archive" }
    private static var databasePath: String { basePath + "/iRRCache/rrdbcache.sqlite" }
    private static let permissionStatus = "QQ 歌词读取被 macOS 拒绝，请在完全磁盘访问中允许 MiPlay"

    private static func valid(_ track: QQMusicLyricsTrack) -> Bool {
        !track.title.isEmpty && [track.title, track.artist, track.album].allSatisfy {
            $0.utf8.count <= 4096 && !$0.unicodeScalars.contains(where: CharacterSet.controlCharacters.contains)
        } && (1...QQMusicLyricsProtocol.maxTrackMilliseconds).contains(track.durationMilliseconds)
    }
    private static func sameTrack(_ left: QQMusicLyricsTrack, _ right: QQMusicLyricsTrack) -> Bool {
        left.title.utf8.elementsEqual(right.title.utf8) && left.artist.utf8.elementsEqual(right.artist.utf8) &&
            left.album.utf8.elementsEqual(right.album.utf8) && left.durationMilliseconds == right.durationMilliseconds
    }
    private static func sameLine(_ left: QQMusicLyricsLine?, _ right: QQMusicLyricsLine?) -> Bool {
        guard let left, let right else { return left == nil && right == nil }
        guard left.text.utf8.elementsEqual(right.text.utf8), left.words.count == right.words.count else { return false }
        return zip(left.words, right.words).allSatisfy {
            $0.text.utf8.elementsEqual($1.text.utf8) && $0.startMilliseconds == $1.startMilliseconds &&
                $0.durationMilliseconds == $1.durationMilliseconds
        }
    }

    private struct Application {
        let pid: pid_t
        let executable: URL
    }
    private static func verifiedApplication() -> Application? {
        let applications = NSWorkspace.shared.runningApplications.filter {
            $0.bundleIdentifier == "com.tencent.QQMusicMac" && !$0.isTerminated
        }
        guard applications.count == 1, let app = applications.first, app.processIdentifier > 0,
              let executable = app.executableURL?.standardizedFileURL.resolvingSymlinksInPath(),
              let bundleURL = app.bundleURL, let bundle = Bundle(url: bundleURL),
              bundle.bundleIdentifier == "com.tencent.QQMusicMac",
              bundle.executableURL?.standardizedFileURL.resolvingSymlinksInPath() == executable else { return nil }
        return Application(pid: app.processIdentifier, executable: executable)
    }
    private static func sameApplication(_ application: Application) -> Bool {
        guard let app = NSRunningApplication(processIdentifier: application.pid), !app.isTerminated,
              app.bundleIdentifier == "com.tencent.QQMusicMac",
              let executable = app.executableURL?.standardizedFileURL.resolvingSymlinksInPath() else { return false }
        return executable == application.executable
    }

    private static func openAudioReadPaths(application: Application, operation: Operation) -> Set<String>? {
        guard sameApplication(application), !operation.cancelled else { return nil }
        let child = Process(), pipe = Pipe()
        child.executableURL = URL(fileURLWithPath: "/usr/sbin/lsof")
        // -p is always intersected with -a; machine fields retain exact names
        // and explicitly distinguish read-only regular FDs from mappings.
        child.arguments = ["-nP", "-a", "-p", String(application.pid), "-F0fatn"]
        child.standardInput = FileHandle.nullDevice
        child.standardError = FileHandle.nullDevice
        child.standardOutput = pipe
        let handle = pipe.fileHandleForReading, fd = handle.fileDescriptor
        defer { try? handle.close(); operation.clear(child) }
        guard fcntl(fd, F_SETFL, fcntl(fd, F_GETFL) | O_NONBLOCK) == 0 else { return nil }
        do { guard try operation.launch(child) else { return nil } }
        catch { return nil }
        let deadline = now + 2
        let maximumBytes = 512 * 1024
        var output = Data(), buffer = [UInt8](repeating: 0, count: 8192)
        func drain() -> Bool {
            while true {
                let count = Darwin.read(fd, &buffer, buffer.count)
                if count > 0 {
                    guard output.count + count <= maximumBytes else { return false }
                    output.append(contentsOf: buffer.prefix(count))
                } else if count < 0 && errno == EINTR { continue }
                else { return true }
            }
        }
        while true {
            guard drain(), !operation.cancelled, now < deadline else { operation.stop(child); return nil }
            if !child.isRunning {
                guard drain(), child.terminationStatus == 0, sameApplication(application) else { return nil }
                break
            }
            usleep(10_000)
        }
        let prefix = Array((basePath + "/iMusic/").utf8)
        var paths = Set<String>()
        var descriptor: String?, access: String?, type: String?, name: String?
        var invalid = false
        func flush() {
            defer { descriptor = nil; access = nil; type = nil; name = nil }
            guard let descriptor, !descriptor.isEmpty, descriptor.utf8.allSatisfy({ (48...57).contains($0) }),
                  access == "r", type == "REG", let name else { return }
            let bytes = Array(name.utf8)
            guard bytes.starts(with: prefix) else { return }
            guard bytes.count <= QQMusicPlaybackArchive.maximumPathBytes,
                  !name.unicodeScalars.contains(where: CharacterSet.controlCharacters.contains),
                  !name.hasSuffix(" (deleted)"),
                  name.split(separator: "/").allSatisfy({ $0 != "." && $0 != ".." }) else { invalid = true; return }
            paths.insert(name)
            if paths.count > QQMusicPlaybackArchive.maximumOpenPaths { invalid = true }
        }
        // lsof's NUL mode still inserts a newline between process/FD records.
        // Newline is not a field delimiter within a legitimate pathname.
        for raw in output.split(separator: 0, omittingEmptySubsequences: true) {
            var field = raw
            while field.first == 10 { field = field.dropFirst() }
            guard let tag = field.first else { continue }
            guard let value = String(data: Data(field.dropFirst()), encoding: .utf8) else { return nil }
            switch tag {
            case 102: flush(); descriptor = value // f
            case 97: access = value // a
            case 116: type = value // t
            case 110: name = value // n
            default: break
            }
        }
        flush()
        return !invalid && !operation.cancelled && sameApplication(application) ? paths : nil
    }

    private struct Fingerprint: Equatable {
        let device: dev_t, inode: ino_t, size: off_t
        let modifiedSeconds: Int, modifiedNanoseconds: Int
        let changedSeconds: Int, changedNanoseconds: Int
        init(_ value: stat) {
            device = value.st_dev; inode = value.st_ino; size = value.st_size
            modifiedSeconds = value.st_mtimespec.tv_sec; modifiedNanoseconds = value.st_mtimespec.tv_nsec
            changedSeconds = value.st_ctimespec.tv_sec; changedNanoseconds = value.st_ctimespec.tv_nsec
        }
    }
    private struct ArchiveCache {
        let fingerprint: Fingerprint
        let entries: [QQMusicPlaybackEntry]
    }
    private struct CacheMetadata: Equatable {
        let database: Fingerprint
        let wal: Fingerprint?
    }
    private enum ReadFailure: Error { case posix(Int32), missing, invalidFile, changed, cancelled }

    private static func isPermissionDenied(_ error: Error) -> Bool {
        if case ReadFailure.posix(let code) = error { return code == EACCES || code == EPERM }
        let value = error as NSError
        return value.domain == NSPOSIXErrorDomain && (value.code == Int(EACCES) || value.code == Int(EPERM))
    }

    /// DB/WAL identity, existence, size and both timestamps, without reading or
    /// copying contents. Failure is distinct from a legitimately absent WAL.
    private static func cacheMetadata() throws -> CacheMetadata {
        guard let database = try metadataFingerprint(databasePath, optional: false) else { throw ReadFailure.missing }
        let wal = try metadataFingerprint(databasePath + "-wal", optional: true)
        guard database.size >= 100, database.size <= QQMusicLiveCacheSnapshot.maximumDatabaseBytes,
              (wal?.size ?? 0) <= QQMusicLiveCacheSnapshot.maximumWALBytes else { throw ReadFailure.invalidFile }
        return CacheMetadata(database: database, wal: wal)
    }

    private static func checkCacheReadable(metadata: CacheMetadata) throws {
        guard try fingerprintPath(databasePath) == metadata.database else { throw ReadFailure.changed }
        if let wal = metadata.wal {
            guard try fingerprintPath(databasePath + "-wal") == wal else { throw ReadFailure.changed }
        } else if try metadataFingerprint(databasePath + "-wal", optional: true) != nil {
            throw ReadFailure.changed
        }
    }

    private static func metadataFingerprint(_ path: String, optional: Bool) throws -> Fingerprint? {
        let (parent, name) = try openParent(path)
        defer { Darwin.close(parent) }
        var value = stat()
        let result = name.withCString { fstatat(parent, $0, &value, AT_SYMLINK_NOFOLLOW) }
        guard result == 0 else {
            let code = errno
            if optional && code == ENOENT { return nil }
            throw ReadFailure.posix(code)
        }
        guard value.st_mode & S_IFMT == S_IFREG else { throw ReadFailure.invalidFile }
        return Fingerprint(value)
    }

    private func playbackEntries(operation: Operation) throws -> [QQMusicPlaybackEntry] {
        let fd = try Self.openReadOnly(Self.archivePath)
        defer { Darwin.close(fd) }
        let before = try Self.fingerprint(fd)
        guard before.size > 0, before.size <= QQMusicPlaybackArchive.maximumArchiveBytes else { throw ReadFailure.invalidFile }
        if let cache = archiveCache, cache.fingerprint == before {
            guard !operation.cancelled, try Self.fingerprintPath(Self.archivePath) == before else { throw ReadFailure.changed }
            return cache.entries
        }
        var data = Data(); data.reserveCapacity(Int(before.size))
        var buffer = [UInt8](repeating: 0, count: 64 * 1024)
        while data.count < Int(before.size) {
            guard !operation.cancelled else { throw ReadFailure.cancelled }
            let remaining = Int(before.size) - data.count
            let count = Darwin.read(fd, &buffer, min(buffer.count, remaining))
            if count < 0 && errno == EINTR { continue }
            if count < 0 { throw ReadFailure.posix(errno) }
            guard count > 0 else { throw ReadFailure.changed }
            data.append(contentsOf: buffer.prefix(count))
        }
        guard try Self.fingerprint(fd) == before, !operation.cancelled else { throw ReadFailure.changed }
        let entries = try QQMusicPlaybackArchive.entries(from: data)
        // Check after parsing too: QQ may atomically replace this large archive
        // while the property-list graph is being inspected.
        guard !operation.cancelled, try Self.fingerprint(fd) == before,
              try Self.fingerprintPath(Self.archivePath) == before else { throw ReadFailure.changed }
        archiveCache = ArchiveCache(fingerprint: before, entries: entries)
        return entries
    }

    private static func fingerprint(_ fd: Int32) throws -> Fingerprint {
        var value = stat()
        guard fstat(fd, &value) == 0 else { throw ReadFailure.posix(errno) }
        guard value.st_mode & S_IFMT == S_IFREG else { throw ReadFailure.invalidFile }
        return Fingerprint(value)
    }
    private static func fingerprintPath(_ path: String) throws -> Fingerprint {
        let fd = try openReadOnly(path)
        defer { Darwin.close(fd) }
        return try fingerprint(fd)
    }
    private static func openReadOnly(_ path: String) throws -> Int32 {
        let (directory, name) = try openParent(path)
        defer { Darwin.close(directory) }
        // Nonblocking open makes an unexpected FIFO/device fail the regular
        // file check instead of stranding this utility worker indefinitely.
        let fd = name.withCString { openat(directory, $0, O_RDONLY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK) }
        guard fd >= 0 else { throw ReadFailure.posix(errno) }
        return fd
    }
    private static func openParent(_ path: String) throws -> (Int32, String) {
        guard path.first == "/", !path.contains("\0") else { throw ReadFailure.invalidFile }
        let components = path.split(separator: "/", omittingEmptySubsequences: false)
        guard components.count > 1, components.dropFirst().allSatisfy({ !$0.isEmpty && $0 != "." && $0 != ".." }) else {
            throw ReadFailure.invalidFile
        }
        var directory = Darwin.open("/", O_RDONLY | O_DIRECTORY | O_CLOEXEC)
        guard directory >= 0 else { throw ReadFailure.posix(errno) }
        do {
            for part in components.dropFirst().dropLast() {
                let next = String(part).withCString { openat(directory, $0, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC) }
                guard next >= 0 else { throw ReadFailure.posix(errno) }
                Darwin.close(directory); directory = next
            }
            return (directory, String(components.last!))
        } catch {
            Darwin.close(directory); throw error
        }
    }

    private final class Operation {
        let epoch: UInt64
        private let lock = NSLock()
        private var invalidated = false
        private var process: Process?
        init(epoch: UInt64) { self.epoch = epoch }
        var cancelled: Bool { lock.lock(); defer { lock.unlock() }; return invalidated }
        func launch(_ process: Process) throws -> Bool {
            lock.lock(); defer { lock.unlock() }
            guard !invalidated else { return false }
            self.process = process
            try process.run()
            return true
        }
        func clear(_ child: Process) {
            lock.lock(); defer { lock.unlock() }
            if process === child { process = nil }
        }
        func stop(_ child: Process) { if child.isRunning { kill(child.processIdentifier, SIGKILL) } }
        func cancel() {
            lock.lock()
            invalidated = true
            let child = process
            process = nil
            lock.unlock()
            if let child { stop(child) }
        }
    }
}
