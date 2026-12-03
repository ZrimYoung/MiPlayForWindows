import AppKit
import Network
import Darwin

/// Reads QQ's own local notification stream. The only outbound frame is the
/// protocol's fixed observer registration; this type has no transport controls,
/// cache readers, credential access, or remote-host configuration.
final class QQMusicLyrics {
    struct Update: Equatable {
        let track: QQMusicLyricsTrack?
        let lyrics: String
        let status: String
        let sourceKey: String?
        let line: QQMusicLyricsLine?
    }

    /// Configure and consume on the main thread, like NowPlayingMonitor.
    var onUpdate: ((Update) -> Void)?

    private let worker = DispatchQueue(label: "MiPlay.qq-lyrics", qos: .utility)
    private let discovery = DispatchQueue(label: "MiPlay.qq-lyrics-discovery", qos: .utility)
    private let lifetime = NSLock()
    private var epoch: UInt64 = 0
    private var expectedRevision: UInt64 = 0
    private var publication: UInt64 = 0
    private var cancellableOperation: Operation?
    private var requested = false
    private var lastDelivered: Update?
    private var lastDeliveredEpoch: UInt64?

    // All fields below are confined to worker.
    private var state = QQMusicLyricsState()
    private var framer = QQMusicLyricsFramer()
    private var appliedExpectedRevision: UInt64 = 0
    private var operation: Operation?
    private var nextRetry = ProcessInfo.processInfo.systemUptime
    private var retryCount = 0
    private var retry: DispatchWorkItem?
    private var initialDeadline: DispatchWorkItem?
    private var loginAccepted = false
    private var receivedSong = false
    private var receivedProgress = false
    private var fault: String?
    private var scheduledUpdate: Update?
    private var scheduledExpectedRevision: UInt64 = 0

    func refresh(expected: QQMusicLyricsTrack?, positionMilliseconds: Int64?, playing: Bool) {
        guard let expected else { reset(); return }
        lifetime.lock()
        requested = true
        expectedRevision &+= 1
        let revision = expectedRevision, request = epoch
        lifetime.unlock()
        worker.async { [weak self] in
            guard let self, self.isCurrent(request, expected: revision) else { return }
            self.appliedExpectedRevision = revision
            self.state.setExpected(track: expected, positionMilliseconds: positionMilliseconds,
                                   playing: playing, at: Self.now)
            self.publish(request)
            if self.operation == nil, Self.now >= self.nextRetry { self.begin(request) }
        }
    }

    /// Invalidate delivery before queueing cleanup; an ownership lookup must not
    /// delay cancellation of its child process or the active socket.
    func reset() {
        lifetime.lock()
        guard requested || cancellableOperation != nil else { lifetime.unlock(); return }
        requested = false
        epoch &+= 1; expectedRevision &+= 1; publication &+= 1
        let request = epoch, revision = expectedRevision
        let old = cancellableOperation
        cancellableOperation = nil
        lifetime.unlock()
        old?.cancel()
        worker.async { [weak self] in
            guard let self, self.isCurrent(request) else { return }
            self.operation?.cancel(); self.operation = nil
            self.retry?.cancel(); self.retry = nil
            self.initialDeadline?.cancel(); self.initialDeadline = nil
            self.state = QQMusicLyricsState(); self.framer = QQMusicLyricsFramer()
            self.fault = nil; self.retryCount = 0; self.nextRetry = Self.now
            self.appliedExpectedRevision = revision
            self.scheduledUpdate = nil
            self.publish(request)
        }
    }

    deinit {
        lifetime.lock()
        let current = cancellableOperation
        cancellableOperation = nil
        lifetime.unlock()
        current?.cancel()
        retry?.cancel(); initialDeadline?.cancel()
    }

    private static var now: TimeInterval { ProcessInfo.processInfo.systemUptime }

    private func isCurrent(_ request: UInt64, expected revision: UInt64? = nil) -> Bool {
        lifetime.lock(); defer { lifetime.unlock() }
        return request == epoch && (revision == nil || revision == expectedRevision)
    }

    private func isCurrent(_ item: Operation) -> Bool {
        operation === item && !item.cancelled && isCurrent(item.epoch)
    }

    private func begin(_ request: UInt64) {
        guard isCurrent(request), state.expectedTrack != nil, operation == nil else { return }
        retry?.cancel(); retry = nil
        let item = Operation(epoch: request)
        lifetime.lock()
        guard request == epoch else { lifetime.unlock(); return }
        cancellableOperation = item
        lifetime.unlock()
        operation = item
        fault = "正在连接 QQ 实时歌词"; publish(request)

        // This only reads the running application's public bundle metadata and
        // an OS-owned listener listing. It never opens QQ's private container.
        discovery.async { [weak self, weak item] in
            guard let self, let item, !item.cancelled else { return }
            let listener = Self.ownedListener(item)
            self.worker.async { [weak self, weak item] in
                guard let self, let item, self.isCurrent(item) else { return }
                guard let listener else {
                    self.failed(item, status: "QQ 实时歌词接口暂不可用，稍后重试"); return
                }
                self.connect(listener, item: item)
            }
        }
    }

    private func connect(_ listener: Listener, item: Operation) {
        guard isCurrent(item), Self.sameApplication(listener) else {
            if isCurrent(item) { failed(item, status: "QQ 音乐已退出，等待重新连接") }
            return
        }
        let connection = NWConnection(host: "127.0.0.1", port: NWEndpoint.Port(rawValue: listener.port)!, using: .tcp)
        connection.stateUpdateHandler = { [weak self, weak item, weak connection] status in
            guard let self, let item, let connection, self.isCurrent(item) else { return }
            switch status {
            case .ready:
                guard Self.sameApplication(listener) else {
                    self.failed(item, status: "QQ 音乐已退出，等待重新连接"); return
                }
                self.sendRegistration(connection, item: item)
            case .failed, .waiting:
                self.failed(item, status: "QQ 实时歌词连接中断，稍后重试")
            case .cancelled:
                break
            default:
                break
            }
        }
        framer = QQMusicLyricsFramer()
        loginAccepted = false; receivedSong = false; receivedProgress = false
        let timeout = DispatchWorkItem { [weak self, weak item] in
            guard let self, let item, self.isCurrent(item) else { return }
            self.failed(item, status: "QQ 实时歌词响应超时，稍后重试")
        }
        initialDeadline = timeout
        worker.asyncAfter(deadline: .now() + 5, execute: timeout)
        if !item.start(connection, queue: worker) { connection.cancel() }
    }

    private func sendRegistration(_ connection: NWConnection, item: Operation) {
        guard isCurrent(item), !item.registrationSent else { return }
        item.registrationSent = true
        // Deliberately no generic send API and no commands selected by input.
        connection.send(content: QQMusicLyricsProtocol.loginFrame, completion: .contentProcessed { [weak self, weak item, weak connection] error in
            guard let self, let item, let connection, self.isCurrent(item) else { return }
            if error != nil { self.failed(item, status: "暂时无法订阅 QQ 实时歌词"); return }
            self.receive(connection, item: item)
        })
    }

    private func receive(_ connection: NWConnection, item: Operation) {
        guard isCurrent(item) else { return }
        connection.receive(minimumIncompleteLength: 1, maximumLength: 64 * 1024) { [weak self, weak item, weak connection] data, _, complete, error in
            guard let self, let item, let connection, self.isCurrent(item) else { return }
            if let data, !data.isEmpty {
                do {
                    for frame in try self.framer.append(data) {
                        guard let event = QQMusicLyricsProtocol.decodeLine(frame) else {
                            if Self.invalidStateFrame(frame) {
                                self.failed(item, status: "QQ 实时歌词格式暂不支持"); return
                            }
                            continue
                        }
                        switch event {
                        case .loginReply(let code):
                            guard code == 0 else {
                                self.failed(item, status: "QQ 未接受实时歌词订阅"); return
                            }
                            self.loginAccepted = true
                        case .song:
                            guard self.loginAccepted else { continue }
                            self.receivedSong = true
                        case .progress:
                            guard self.loginAccepted else { continue }
                            self.receivedProgress = true
                        default:
                            guard self.loginAccepted else { continue }
                        }
                        // The state model handles initial stale lyric snapshots,
                        // track boundaries, seek resets, and original timestamps.
                        self.state.receive(event, at: Self.now)
                        if self.loginAccepted && self.receivedSong && self.receivedProgress {
                            self.initialDeadline?.cancel(); self.initialDeadline = nil
                            self.retryCount = 0; self.fault = nil
                        }
                        self.publish(item.epoch)
                    }
                } catch {
                    self.failed(item, status: "QQ 实时歌词格式暂不支持"); return
                }
            }
            if error != nil || complete {
                self.failed(item, status: "QQ 实时歌词连接已断开，稍后重试")
            } else {
                self.receive(connection, item: item)
            }
        }
    }

    private func failed(_ item: Operation, status: String) {
        guard isCurrent(item) else { return }
        item.cancel(); operation = nil
        lifetime.lock()
        if cancellableOperation === item { cancellableOperation = nil }
        lifetime.unlock()
        initialDeadline?.cancel(); initialDeadline = nil
        state.disconnect(); framer = QQMusicLyricsFramer()
        fault = status; publish(item.epoch)
        let delays: [TimeInterval] = [2, 5, 10, 30]
        let delay = delays[min(retryCount, delays.count - 1)]
        retryCount = min(retryCount + 1, delays.count)
        nextRetry = Self.now + delay
        let retry = DispatchWorkItem { [weak self] in
            guard let self, self.isCurrent(item.epoch), self.state.expectedTrack != nil else { return }
            self.retry = nil; self.begin(item.epoch)
        }
        self.retry?.cancel(); self.retry = retry
        worker.asyncAfter(deadline: .now() + delay, execute: retry)
    }

    private func publish(_ request: UInt64) {
        guard isCurrent(request) else { return }
        let update = Update(track: state.expectedTrack, lyrics: state.lyrics, status: fault ?? state.status,
            sourceKey: state.verifiedSource ? "\(request):\(state.sourceRevision)" : nil,
            line: state.currentLine)
        let revision = appliedExpectedRevision
        guard update != scheduledUpdate || revision != scheduledExpectedRevision else { return }
        scheduledUpdate = update; scheduledExpectedRevision = revision
        lifetime.lock()
        publication &+= 1
        let sequence = publication
        lifetime.unlock()
        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            self.lifetime.lock()
            let current = self.epoch == request && self.expectedRevision == revision && self.publication == sequence
            self.lifetime.unlock()
            guard current, self.lastDeliveredEpoch != request || self.lastDelivered != update else { return }
            self.lastDelivered = update
            self.lastDeliveredEpoch = request
            self.onUpdate?(update)
        }
    }

    private struct Listener {
        let pid: pid_t
        let executable: URL
        let port: UInt16
    }

    private static func invalidStateFrame(_ data: Data) -> Bool {
        guard let value = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else { return true }
        if value["reply"] as? String == "login" { return true }
        guard let kind = value["notify"] as? String else { return false }
        return ["song", "status", "lyric", "progress"].contains(kind)
    }

    private static func sameApplication(_ listener: Listener) -> Bool {
        guard let app = NSRunningApplication(processIdentifier: listener.pid), !app.isTerminated,
              app.bundleIdentifier == "com.tencent.QQMusicMac",
              let actual = app.executableURL else { return false }
        return actual.standardizedFileURL.resolvingSymlinksInPath() == listener.executable
    }

    private static func ownedListener(_ operation: Operation) -> Listener? {
        guard !operation.cancelled,
              let app = NSWorkspace.shared.runningApplications.first(where: {
                  $0.bundleIdentifier == "com.tencent.QQMusicMac" && !$0.isTerminated
              }), app.processIdentifier > 0,
              let executable = app.executableURL?.standardizedFileURL.resolvingSymlinksInPath(),
              let bundleURL = app.bundleURL, let bundle = Bundle(url: bundleURL),
              bundle.bundleIdentifier == "com.tencent.QQMusicMac",
              bundle.executableURL?.standardizedFileURL.resolvingSymlinksInPath() == executable else { return nil }
        let process = Process(), pipe = Pipe()
        process.executableURL = URL(fileURLWithPath: "/usr/sbin/lsof")
        process.arguments = ["-nP", "-a", "-p", String(app.processIdentifier), "-iTCP", "-sTCP:LISTEN", "-F", "n"]
        process.standardOutput = pipe; process.standardError = FileHandle.nullDevice; process.standardInput = FileHandle.nullDevice
        let handle = pipe.fileHandleForReading, descriptor = handle.fileDescriptor
        defer { try? handle.close(); operation.clearProcess(process) }
        guard fcntl(descriptor, F_SETFL, fcntl(descriptor, F_GETFL) | O_NONBLOCK) == 0 else { return nil }
        do { guard try operation.launch(process) else { return nil } }
        catch { return nil }
        var data = Data(), buffer = [UInt8](repeating: 0, count: 4096)
        let deadline = now + 1.5
        var bounded = true
        repeat {
            while true {
                let count = Darwin.read(descriptor, &buffer, buffer.count)
                if count > 0 { data.append(contentsOf: buffer.prefix(count)) }
                else if count < 0 && errno == EINTR { continue }
                else { break }
                if data.count > 16 * 1024 { bounded = false; break }
            }
            if operation.cancelled || !bounded || now >= deadline { operation.stopProcess(process); return nil }
            if !process.isRunning {
                // The process may have written its last bytes between our
                // nonblocking read and the exit observation.
                while true {
                    let count = Darwin.read(descriptor, &buffer, buffer.count)
                    if count > 0 { data.append(contentsOf: buffer.prefix(count)) }
                    else if count < 0 && errno == EINTR { continue }
                    else { break }
                    if data.count > 16 * 1024 { return nil }
                }
                break
            }
            usleep(10_000)
        } while true
        guard process.terminationStatus == 0, !operation.cancelled,
              let output = String(data: data, encoding: .utf8) else { return nil }
        let names = Set(output.components(separatedBy: .newlines))
        for port: UInt16 in [19443, 19444, 49200, 59300] where names.contains("n127.0.0.1:\(port)") {
            let listener = Listener(pid: app.processIdentifier, executable: executable, port: port)
            return sameApplication(listener) ? listener : nil
        }
        return nil
    }

    /// Synchronous cancellation is independent of the worker's bounded lookup.
    private final class Operation {
        let epoch: UInt64
        private let lock = NSLock()
        private var invalidated = false
        private var process: Process?
        private var connection: NWConnection?
        var registrationSent = false // worker-only
        init(epoch: UInt64) { self.epoch = epoch }
        var cancelled: Bool { lock.lock(); defer { lock.unlock() }; return invalidated }
        func launch(_ process: Process) throws -> Bool {
            lock.lock(); defer { lock.unlock() }
            guard !invalidated else { return false }
            self.process = process
            try process.run()
            return true
        }
        func clearProcess(_ value: Process) {
            lock.lock(); defer { lock.unlock() }
            if process === value { process = nil }
        }
        func stopProcess(_ process: Process) {
            if process.isRunning { kill(process.processIdentifier, SIGKILL) }
        }
        func start(_ connection: NWConnection, queue: DispatchQueue) -> Bool {
            lock.lock(); defer { lock.unlock() }
            guard !invalidated else { return false }
            self.connection = connection
            connection.start(queue: queue)
            return true
        }
        func cancel() {
            lock.lock()
            invalidated = true
            let process = self.process, connection = self.connection
            self.process = nil; self.connection = nil
            lock.unlock()
            if let process { stopProcess(process) }
            connection?.cancel()
        }
    }
}
