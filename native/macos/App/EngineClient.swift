import AppKit
import SwiftUI
import Combine
import AVFoundation

struct SpeakerCard: Codable, Identifiable {
    let id: String
    var name: String
    var model: String
    var online: Bool
    var selected: Bool
    var state: String
    var message: String
    var volume: Int?
    var delayMilliseconds: Int
    var groupId: String? = nil
    var groupName: String? = nil
    var channel: String? = nil
    var failure: String? = nil
    var transport: String? = nil
    var channelRoute: String? = nil
    var diagnostics: DesktopDiagnostic? = nil
    var isLocalReceiver: Bool? = nil
    var isDlna: Bool { transport == "DLNA" }
    var isActive: Bool { state == "Casting" || state == "Paused" }
    var isConnecting: Bool { state == "Connecting" || state == "Reconnecting" }
    var isWaitingForDevice: Bool { state == "WaitingForDevice" }
    var isRecovering: Bool { state == "Reconnecting" || isWaitingForDevice }
}
struct DesktopDiagnostic: Codable {
    var bufferedMilliseconds: Int
    var overruns: Int64
    var underruns: Int64
    var accessUnits: Int64
    var rtpFrames: Int64
    var wireBytes: Int64
    var maximumMediaSendGapMilliseconds: Double
    var maximumInterReceiverSendSkewMilliseconds: Double
    var encoderPendingInputFrames: Int
    var encoderBufferedAccessUnits: Int
    var audioCapture: AudioCaptureInfo? = nil
    var receiverPaused: Bool? = nil
    var receiverReportedLatencyMilliseconds: Int? = nil
    var receiverReportedRtpPacketCount: Int64? = nil
    var receiverReportedBitrate: Int? = nil
    var castDurationSeconds: Double? = nil
    var transportState: String? = nil

    var receiverPlaybackDescription: String {
        guard let receiverPaused else { return "—" }
        return receiverPaused ? "已暂停" : "未暂停"
    }
    var receiverLatencyDescription: String {
        receiverReportedLatencyMilliseconds.map { "\($0) ms" } ?? "—"
    }
    var receiverBitrateDescription: String {
        receiverReportedBitrate.map { String(format: "%.0f kbps", Double($0) / 1000) } ?? "—"
    }
    var durationDescription: String {
        guard let castDurationSeconds, castDurationSeconds.isFinite else { return "—" }
        let seconds = Int(max(0, min(castDurationSeconds, Double(Int.max / 2))).rounded(.down))
        return seconds >= 3600
            ? String(format: "%02d:%02d:%02d", seconds / 3600, seconds / 60 % 60, seconds % 60)
            : String(format: "%02d:%02d", seconds / 60, seconds % 60)
    }
    var transportStateDescription: String {
        switch transportState {
        case "Idle": return "未连接"
        case "Connecting": return "正在连接"
        case "Bootstrapping", "AwaitingReceiver": return "准备播放"
        case "Streaming": return "传输中"
        case "Stopping": return "正在停止"
        case "Error": return "连接异常"
        default: return "—"
        }
    }
}
struct DesktopLoudnessOptions: Codable {
    var enabled: Bool
    var targetLufs: Double
}
struct DesktopLoudnessStatus: Codable {
    var gainDb: Double
    var learnedLufs: Double?
}
struct DesktopLocalOutput: Codable, Identifiable, Equatable {
    var deviceId: String
    var volume = 70
    var delayMilliseconds = 0
    var standaloneDelayMilliseconds: Int? = nil
    var id: String { deviceId }
}
struct DesktopSnapshot: Codable {
    var revision: Int64 = 0
    var speakers: [SpeakerCard] = []
    var scanning = false
    var discoveryMessage = "正在查找附近音箱…"
    var muteLocalOutput = false
    var supportsLocalMute = true
    var synchronizedPlayback = true
    var audioBitRate = 256000
    var audioSource: DesktopAudioSource? = nil
    var outputDevices: [DesktopAudioSourceItem]? = nil
    var inputDevices: [DesktopAudioSourceItem]? = nil
    var candidateProcesses: [DesktopAudioSourceItem]? = nil
    var dlnaEnabled: Bool? = nil
    var masterVolume: Int? = nil
    var canAdjustMasterVolume: Bool? = nil
    var canControlPlayback: Bool? = nil
    var playbackPaused: Bool? = nil
    var playbackControlBusy: Bool? = nil
    var localOutputs: [DesktopLocalOutput]? = nil
    var localPlaybackStatus: String? = nil
    var loudness: DesktopLoudnessOptions? = nil
    var loudnessStatus: DesktopLoudnessStatus? = nil
    var selectedLocalOutputIds: [String]? = nil
    var activeLocalOutputIds: [String]? = nil
    var localFollowsNetworkClock: Bool? = nil
    var followsLocalPlayback: Bool { selectedLocalOutputIds?.isEmpty == false }
    var supportsLocalOutputSelection: Bool {
        synchronizedPlayback && (audioSource?.mode == "input" || audioSource?.mode == "process")
    }
    var physicalOutputs: [DesktopAudioSourceItem] {
        (outputDevices ?? []).filter { $0.physicalOutput == true && $0.virtualDevice != true }
    }
    var captureDescription: String {
        guard let source = audioSource else { return "此 Mac 正在播放的所有声音" }
        if source.mode == "input" {
            let name = inputDevices?.first(where: { $0.id == source.inputDeviceId })?.displayName ?? "所选虚拟声卡"
            return "读取 \(name) 的声音"
        }
        if source.mode == "process" {
            let name = candidateProcesses?.first(where: { $0.processId == source.processId })?.displayName ?? "所选应用"
            return "仅捕获 \(name) 的声音"
        }
        if !source.outputDeviceId.isEmpty {
            let name = outputDevices?.first(where: { $0.id == source.outputDeviceId })?.displayName ?? "所选输出设备"
            return "捕获 \(name) 的声音"
        }
        return "此 Mac 正在播放的所有声音"
    }
}
private struct EngineEvent: Decodable {
    let event: String
    let snapshot: DesktopSnapshot?
    let message: String?
    let path: String?
}

final class EngineClient: ObservableObject {
    @Published var snapshot = DesktopSnapshot()
    @Published var error = ""
    @Published var connected = false
    private var process: Process?
    private var input: FileHandle?
    private var outputPipe: Pipe?
    private var errorPipe: Pipe?
    private let reader = DispatchQueue(label: "com.zrim.miplay.reader")
    private let writer = DispatchQueue(label: "com.zrim.miplay.writer")
    private var incoming = Data()
    private var quitting = false
    private var onExit: (() -> Void)?
    private var sleepObserver: NSObjectProtocol?
    private var delayTimer: Timer?
    private var pendingDelays: [String: (id: String, command: String, value: Int)] = [:]
    private var inputPermissionRequestRunning = false
    private var inputPermissionGeneration = 0
    private var pendingInputStarts: [String: (command: String, id: String?)] = [:]
    private var mediaTimer: Timer?
    private var mediaSubscription: AnyCancellable?
    let media = NowPlayingMonitor()
    let preview: Bool

    init(preview: Bool = false) {
        self.preview = preview
        if preview {
            media.setPreview()
            if CommandLine.arguments.contains("--media-fixture") {
                media.item = NowPlayingItem(title: "示例歌曲", artist: "示例歌手", album: "示例专辑 · 2026", source: "QQ 音乐",
                    artwork: nil, duration: 218, elapsed: 82, playing: true, timestamp: Date())
            }
            connected = true
            snapshot.masterVolume = 38
            snapshot.canAdjustMasterVolume = true
            snapshot.canControlPlayback = true
            snapshot.playbackPaused = false
            snapshot.playbackControlBusy = false
            snapshot.discoveryMessage = "3 台音箱在线 · 自动发现中"
            snapshot.speakers = [
                SpeakerCard(id: "art", name: "客厅 · 小爱音箱 Art", model: "", online: true, selected: true,
                            state: "Casting", message: "正在投放", volume: 38, delayMilliseconds: 200),
                SpeakerCard(id: "pro", name: "书房 · Xiaomi 智能音箱 Pro", model: "", online: true, selected: true,
                            state: "Casting", message: "正在投放", volume: 26, delayMilliseconds: 500),
                SpeakerCard(id: "other", name: "卧室音箱", model: "", online: true, selected: false,
                            state: "Idle", message: "点选加入投放", volume: nil, delayMilliseconds: 1000)
            ]
            if CommandLine.arguments.contains("--stereo-fixture") {
                snapshot.speakers = [
                    SpeakerCard(id: "pro", name: "ZrSpeaker Pro", model: "OH2P", online: true, selected: false,
                                state: "Idle", message: "点选加入投放", volume: 30, delayMilliseconds: 1000),
                    SpeakerCard(id: "left", name: "ZrSpeaker Art L", model: "L09A", online: true, selected: true,
                                state: "Casting", message: "正在投放", volume: 32, delayMilliseconds: 1000,
                                groupId: "preview", groupName: "ZrSpeakerStereo", channel: "left"),
                    SpeakerCard(id: "right", name: "ZrSpeaker Art R", model: "L09A", online: true, selected: true,
                                state: "Casting", message: "正在投放", volume: CommandLine.arguments.contains("--group-mismatch-fixture") ? 28 : 32, delayMilliseconds: 1000,
                                groupId: "preview", groupName: "ZrSpeakerStereo", channel: "right")
                ]
                if CommandLine.arguments.contains("--group-offline-fixture") || CommandLine.arguments.contains("--group-partial-fixture") {
                    snapshot.speakers[1].selected = false
                    snapshot.speakers[1].state = "Error"
                    snapshot.speakers[1].failure = "Offline"
                    snapshot.speakers[1].message = "音箱连接中断"
                    snapshot.speakers[1].online = !CommandLine.arguments.contains("--group-offline-fixture")
                }
            }
            if CommandLine.arguments.contains("--multi-route-fixture"), let index = snapshot.speakers.firstIndex(where: { $0.id == "pro" }) {
                snapshot.speakers[index].selected = true
                snapshot.speakers[index].state = "Casting"
                snapshot.speakers[index].message = "正在投放"
                snapshot.speakers[index].volume = 38
            }
            if CommandLine.arguments.contains("--sources-fixture") {
                snapshot.audioSource = DesktopAudioSource()
                snapshot.outputDevices = [DesktopAudioSourceItem(id: "builtin", displayName: "Mac 扬声器"), DesktopAudioSourceItem(id: "display", displayName: "外接显示器")]
                snapshot.candidateProcesses = [DesktopAudioSourceItem(id: "process:100", displayName: "音乐", processId: 100), DesktopAudioSourceItem(id: "process:200", displayName: "QQ 音乐", processId: 200)]
                snapshot.dlnaEnabled = true
                snapshot.speakers[0].channelRoute = "LeftAsMono"
                snapshot.speakers[0].diagnostics = DesktopDiagnostic(bufferedMilliseconds: 34, overruns: 0, underruns: 2,
                    accessUnits: 5800, rtpFrames: 12000, wireBytes: 1500000, maximumMediaSendGapMilliseconds: 24,
                    maximumInterReceiverSendSkewMilliseconds: 0.7, encoderPendingInputFrames: 1, encoderBufferedAccessUnits: 2,
                    receiverPaused: false, receiverReportedLatencyMilliseconds: 800, receiverReportedRtpPacketCount: 11800,
                    receiverReportedBitrate: 256000, castDurationSeconds: 126, transportState: "Streaming")
                snapshot.speakers[2].transport = "DLNA"
            }
            if CommandLine.arguments.contains("--input-fixture") {
                var source = DesktopAudioSource(); source.mode = "input"; source.inputDeviceId = "BlackHole16ch_UID"
                snapshot.audioSource = source
                snapshot.supportsLocalMute = false; snapshot.muteLocalOutput = false
                snapshot.inputDevices = CommandLine.arguments.contains("--input-missing-fixture") ? [] :
                    [DesktopAudioSourceItem(id: "BlackHole16ch_UID", displayName: "BlackHole 16ch", channels: 16, sampleRate: 48000, virtualDevice: true)]
                var levels = Array(repeating: 0.0, count: 16); levels[0] = 0.3; levels[1] = 0.4
                snapshot.speakers[0].diagnostics = DesktopDiagnostic(bufferedMilliseconds: 42, overruns: 0, underruns: 0,
                    accessUnits: 1000, rtpFrames: 4000, wireBytes: 700000, maximumMediaSendGapMilliseconds: 22,
                    maximumInterReceiverSendSkewMilliseconds: 0.2, encoderPendingInputFrames: 1, encoderBufferedAccessUnits: 0,
                    audioCapture: AudioCaptureInfo(sourceFormat: AudioCaptureFormat(sampleRate: 48000, channels: 16, bitsPerSample: 32, sampleType: "Float"),
                        deliveredFormat: AudioCaptureFormat(sampleRate: 48000, channels: 2, bitsPerSample: 16, sampleType: "SignedInteger"),
                        capturedFrames: 48000, droppedFrames: 0, downmixPolicy: "FirstStereoPair", sourceChannelPeakLevels: levels))
            }
            if CommandLine.arguments.contains("--diagnostics-fixture") {
                snapshot.speakers[0].diagnostics = DesktopDiagnostic(bufferedMilliseconds: 34, overruns: 0, underruns: 2,
                    accessUnits: 5800, rtpFrames: 12000, wireBytes: 1500000, maximumMediaSendGapMilliseconds: 24,
                    maximumInterReceiverSendSkewMilliseconds: 0.7, encoderPendingInputFrames: 1, encoderBufferedAccessUnits: 2,
                    receiverPaused: false, receiverReportedLatencyMilliseconds: 800, receiverReportedRtpPacketCount: 11800,
                    receiverReportedBitrate: 256000, castDurationSeconds: 126, transportState: "Streaming")
                snapshot.speakers[1].diagnostics = DesktopDiagnostic(bufferedMilliseconds: 20, overruns: 0, underruns: 0,
                    accessUnits: 5800, rtpFrames: 12000, wireBytes: 1500000, maximumMediaSendGapMilliseconds: 23,
                    maximumInterReceiverSendSkewMilliseconds: 0.7, encoderPendingInputFrames: 0, encoderBufferedAccessUnits: 0,
                    castDurationSeconds: 126, transportState: "Streaming")
            }
            if CommandLine.arguments.contains("--recovery-fixture") {
                let grouped = CommandLine.arguments.contains("--group-recovery-fixture")
                let targetId = grouped ? "left" : "pro"
                if let index = snapshot.speakers.firstIndex(where: { $0.id == targetId }) {
                    snapshot.speakers[index].selected = true
                    snapshot.speakers[index].online = false
                    snapshot.speakers[index].state = "WaitingForDevice"
                    snapshot.speakers[index].failure = "Offline"
                    snapshot.speakers[index].message = "等待音箱重新上线 · 其他音箱继续播放"
                    if CommandLine.arguments.contains("--rediscovered-paused-fixture") {
                        snapshot.speakers[index].online = true
                        snapshot.speakers[index].message = "已重新发现，继续投放后自动补连"
                    }
                    if CommandLine.arguments.contains("--reconnecting-fixture") {
                        snapshot.speakers[index].online = true
                        snapshot.speakers[index].state = "Reconnecting"
                        snapshot.speakers[index].message = "正在重新连接（1/3）· 其他音箱继续播放"
                    }
                }
            }
            snapshot.masterVolume = snapshot.speakers.filter { $0.selected && $0.isActive }.compactMap(\.volume).max()
            snapshot.canAdjustMasterVolume = snapshot.masterVolume != nil
            snapshot.canControlPlayback = snapshot.speakers.contains { $0.selected && $0.isActive && !$0.isDlna } &&
                !snapshot.speakers.contains { $0.selected && $0.isConnecting && !$0.isDlna }
            if CommandLine.arguments.contains("--paused-fixture") || CommandLine.arguments.contains("--rediscovered-paused-fixture") {
                snapshot.playbackPaused = true
                for index in snapshot.speakers.indices where snapshot.speakers[index].selected && snapshot.speakers[index].isActive && !snapshot.speakers[index].isDlna {
                    snapshot.speakers[index].state = "Paused"
                    snapshot.speakers[index].message = "已暂停投放"
                    snapshot.speakers[index].diagnostics?.receiverPaused = true
                }
            }
        }
    }
    func start() {
        guard !preview, process == nil else { return }
        let executable = Bundle.main.executableURL!.deletingLastPathComponent().appendingPathComponent("MiPlay.Engine")
        let child = Process(), stdin = Pipe(), stdout = Pipe(), stderr = Pipe()
        child.executableURL = executable
        var environment = ProcessInfo.processInfo.environment
        environment["MIPLAY_SOURCE_NAME"] = Host.current().localizedName ?? ProcessInfo.processInfo.hostName
        child.environment = environment
        child.standardInput = stdin; child.standardOutput = stdout; child.standardError = stderr
        input = stdin.fileHandleForWriting; outputPipe = stdout; errorPipe = stderr
        stdout.fileHandleForReading.readabilityHandler = { [weak self] handle in
            let data = handle.availableData
            guard !data.isEmpty else { handle.readabilityHandler = nil; return }
            self?.reader.async { [weak self] in self?.consume(data) }
        }
        stderr.fileHandleForReading.readabilityHandler = { [weak self] handle in
            let data = handle.availableData
            guard !data.isEmpty else { handle.readabilityHandler = nil; return }
            let message = String(decoding: data.prefix(2048), as: UTF8.self)
            DispatchQueue.main.async { [weak self] in self?.error = message }
        }
        child.terminationHandler = { [weak self] _ in
            DispatchQueue.main.async {
                guard let self else { return }
                self.connected = false
                self.stopMediaForwarding()
                self.media.stop()
                self.outputPipe?.fileHandleForReading.readabilityHandler = nil
                self.errorPipe?.fileHandleForReading.readabilityHandler = nil
                self.input = nil
                if !self.quitting {
                    self.error = "投放服务已退出。请重新打开应用。"
                    for index in self.snapshot.speakers.indices {
                        self.snapshot.speakers[index].selected = false
                        self.snapshot.speakers[index].state = "Error"
                        self.snapshot.speakers[index].message = "投放服务已退出"
                    }
                }
                self.onExit?(); self.onExit = nil
            }
        }
        do {
            try child.run(); process = child; connected = true
            mediaSubscription = media.$item.receive(on: DispatchQueue.main).sink { [weak self] item in
                self?.forwardMedia(item)
            }
            let timer = Timer(timeInterval: 1, repeats: true) { [weak self] _ in
                guard let self else { return }; self.forwardMedia(self.media.item)
            }
            RunLoop.main.add(timer, forMode: .common); mediaTimer = timer
            media.start()
            sleepObserver = NSWorkspace.shared.notificationCenter.addObserver(forName: NSWorkspace.willSleepNotification,
                object: nil, queue: .main) { [weak self] _ in self?.send("stopAll") }
        } catch { self.error = "无法启动投放服务：\(error.localizedDescription)" }
    }
    private func consume(_ data: Data) {
        incoming.append(data)
        while let newline = incoming.firstIndex(of: 10) {
            let line = incoming.prefix(upTo: newline)
            incoming.removeSubrange(...newline)
            guard let event = try? JSONDecoder().decode(EngineEvent.self, from: line) else { continue }
            DispatchQueue.main.async { [weak self] in
                guard let self else { return }
                if let snapshot = event.snapshot, snapshot.revision >= self.snapshot.revision {
                    let sourceChanged = snapshot.audioSource != self.snapshot.audioSource
                    self.snapshot = snapshot
                    if sourceChanged {
                        self.send("media", value: NSNull())
                        self.media.setCaptureBundle(self.selectedCaptureBundle)
                    }
                }
                if let message = event.message { self.error = message }
                if let path = event.path { NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: path)]) }
            }
        }
    }
    func send(_ command: String, id: String? = nil, value: Any? = nil) {
        guard !preview, connected, !quitting else { return }
        let selecting = command == "select" || command == "selectGroup" || command == "selectLocal"
        if command == "stopAll" || command == "audioSource" || (selecting && value as? Bool == false) {
            inputPermissionGeneration += 1
            pendingInputStarts.removeAll()
        }
        if selecting, value as? Bool == true, let source = snapshot.audioSource, source.mode == "input",
           !(snapshot.inputDevices ?? []).contains(where: { $0.id == source.inputDeviceId }) {
            error = "未找到所选虚拟声卡。请安装或连接 BlackHole，并在设置中刷新音源。"
            return
        }
        if selecting, value as? Bool == true, snapshot.audioSource?.mode == "input",
           requestInputPermissionIfNeeded(command: command, id: id) { return }
        var object: [String: Any] = ["command": command]
        if let id { object["id"] = id }
        if let value { object["value"] = value }
        guard var data = try? JSONSerialization.data(withJSONObject: object) else { return }
        data.append(10)
        let handle = input
        writer.async { [weak self] in
            do { try handle?.write(contentsOf: data) }
            catch { DispatchQueue.main.async { [weak self] in self?.error = "无法发送操作，请重新打开应用。" } }
        }
    }
    /// Request only when the user starts a virtual-input route, in the GUI host.
    /// Stopping or changing sources while the prompt is open cancels that intent.
    private func requestInputPermissionIfNeeded(command: String, id: String?) -> Bool {
        switch AVCaptureDevice.authorizationStatus(for: .audio) {
        case .authorized: return false
        case .notDetermined:
            pendingInputStarts["\(command):\(id ?? "")"] = (command, id)
            guard !inputPermissionRequestRunning else { return true }
            inputPermissionRequestRunning = true
            let generation = inputPermissionGeneration, source = snapshot.audioSource
            AVCaptureDevice.requestAccess(for: .audio) { [weak self] granted in
                DispatchQueue.main.async {
                    guard let self else { return }
                    self.inputPermissionRequestRunning = false
                    let pending = Array(self.pendingInputStarts.values)
                    self.pendingInputStarts.removeAll()
                    guard self.connected, !self.quitting,
                          generation == self.inputPermissionGeneration, source == self.snapshot.audioSource else { return }
                    if granted {
                        for start in pending { self.send(start.command, id: start.id, value: true) }
                    } else { self.error = Self.inputPermissionHelp }
                }
            }
            return true
        case .denied, .restricted:
            error = Self.inputPermissionHelp
            return true
        @unknown default:
            error = "无法确认音频输入权限，请检查系统隐私设置。"
            return true
        }
    }
    private static let inputPermissionHelp = "请在系统设置 → 隐私与安全性 → 麦克风中允许 MiPlay 读取虚拟声卡输入。"
    // Send the latest target at most every 120 ms, including while dragging.
    // Coalescing lives outside the view so snapshot refreshes cannot cancel a gesture.
    func setDelay(id: String, grouped: Bool, milliseconds: Int) {
        enqueueDelay(grouped ? "groupDelay" : "delay", id: id, milliseconds: milliseconds)
    }
    func setLocalDelay(id: String, followingNetwork: Bool, milliseconds: Int) {
        enqueueDelay(followingNetwork ? "localDelay" : "localStandaloneDelay", id: id, milliseconds: milliseconds)
    }
    private func enqueueDelay(_ command: String, id: String, milliseconds: Int) {
        pendingDelays["\(command):\(id)"] = (id, command, milliseconds)
        guard delayTimer == nil else { return }
        let timer = Timer(timeInterval: 0.12, repeats: false) { [weak self] _ in
            guard let self else { return }
            let values = self.pendingDelays.values
            self.pendingDelays.removeAll(); self.delayTimer = nil
            for target in values {
                self.send(target.command, id: target.id, value: target.value)
            }
        }
        RunLoop.main.add(timer, forMode: .common); delayTimer = timer
    }
    private var selectedCaptureBundle: String? {
        guard snapshot.audioSource?.mode == "process" else { return nil }
        guard let pid = snapshot.audioSource?.processId,
              let app = NSRunningApplication(processIdentifier: pid_t(pid)), !app.isTerminated,
              let bundle = app.bundleIdentifier, !bundle.isEmpty else { return "" }
        return bundle
    }
    private func forwardMedia(_ item: NowPlayingItem?) {
        guard connected, !preview, !quitting else { return }
        guard let item, media.enabled else {
            send("media", value: NSNull()); return
        }
        if let captureBundle = selectedCaptureBundle, item.bundleIdentifier != captureBundle {
            send("media", value: NSNull()); return
        }
        func milliseconds(_ value: Double?) -> Int64 {
            guard let value, value.isFinite else { return 0 }
            return Int64(min(Double(Int32.max), max(0, value * 1000)))
        }
        send("media", value: [
            "title": String(item.title.prefix(512)), "artist": String(item.artist.prefix(512)),
            "album": String(item.album.prefix(512)), "source": String(item.source.prefix(512)),
            "durationMilliseconds": milliseconds(item.duration),
            "positionMilliseconds": milliseconds(item.position(at: Date())),
            "playing": item.playing, "playbackRate": min(4, max(0, item.playbackRate)),
            "artworkBase64": item.artworkBase64,
            "lyrics": item.lyrics
        ])
    }
    private func stopMediaForwarding() {
        mediaTimer?.invalidate(); mediaTimer = nil; mediaSubscription?.cancel(); mediaSubscription = nil
    }
    func stopAll() { send("stopAll") }
    func shutdown(_ completion: @escaping () -> Void) {
        delayTimer?.invalidate(); delayTimer = nil; pendingDelays.removeAll()
        stopMediaForwarding()
        media.stop()
        guard let process, process.isRunning else { completion(); return }
        quitting = true; onExit = completion
        if let sleepObserver { NSWorkspace.shared.notificationCenter.removeObserver(sleepObserver) }
        let handle = input
        writer.async { try? handle?.close() } // EOF triggers the engine's awaited cleanup.
        DispatchQueue.main.asyncAfter(deadline: .now() + 8) { [weak self] in
            guard let self, self.process?.isRunning == true else { return }
            self.process?.terminate()
        }
    }
}
