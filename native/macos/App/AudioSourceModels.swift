import Foundation

enum AudioCaptureMethod: String, CaseIterable {
    case system, driver
    var label: String {
        switch self {
        case .system: return "系统捕获（默认）"
        case .driver: return "驱动模式（BlackHole）"
        }
    }
    var detail: String {
        switch self {
        case .system: return "沿用原来的捕获方式，读取 Mac 正在播放的声音，无需安装额外驱动。"
        case .driver: return "从 BlackHole 虚拟声卡读取声音，可保留输入的多声道。"
        }
    }
}

struct DesktopAudioSource: Codable, Equatable {
    var mode = "system"
    var outputDeviceId = ""
    var inputDeviceId = ""
    var processId: Int? = nil
    var includeChildren = true
    var captureMethod: AudioCaptureMethod {
        get { mode == "input" ? .driver : .system }
        set {
            if newValue == .driver { mode = "input" }
            else if mode == "input" { mode = "system" }
        }
    }
    init() {}
    private enum CodingKeys: String, CodingKey { case mode, outputDeviceId, inputDeviceId, processId, includeChildren }
    init(from decoder: Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        mode = try values.decodeIfPresent(String.self, forKey: .mode) ?? "system"
        outputDeviceId = try values.decodeIfPresent(String.self, forKey: .outputDeviceId) ?? ""
        inputDeviceId = try values.decodeIfPresent(String.self, forKey: .inputDeviceId) ?? ""
        processId = try values.decodeIfPresent(Int.self, forKey: .processId)
        includeChildren = try values.decodeIfPresent(Bool.self, forKey: .includeChildren) ?? true
    }
    var dictionary: [String: Any] {
        ["mode": mode, "outputDeviceId": outputDeviceId, "inputDeviceId": inputDeviceId,
         "processId": processId.map { $0 as Any } ?? NSNull(), "includeChildren": includeChildren]
    }
}
struct DesktopAudioSourceItem: Codable, Identifiable, Equatable {
    let id: String
    let displayName: String
    var processId: Int? = nil
    var channels: Int? = nil
    var sampleRate: Double? = nil
    var virtualDevice: Bool? = nil
    var physicalOutput: Bool? = nil
    var inputLabel: String { channels.map { "\(displayName) · \($0) 声道" } ?? displayName }
}
struct AudioCaptureFormat: Codable {
    var sampleRate: Double
    var channels: Int
    var bitsPerSample: Int
    var sampleType: String
    var summary: String {
        "\(String(format: "%g", sampleRate / 1000)) kHz · \(bitsPerSample) 位\(sampleType == "Float" ? "浮点" : "整数") · \(channels) 声道"
    }
}
struct AudioCaptureInfo: Codable {
    var sourceFormat: AudioCaptureFormat
    var deliveredFormat: AudioCaptureFormat
    var capturedFrames: Int64
    var droppedFrames: Int64
    var downmixPolicy: String?
    var sourceChannelPeakLevels: [Double]?
    var activeChannelsSummary: String? {
        guard let levels = sourceChannelPeakLevels, levels.count == sourceFormat.channels,
              levels.allSatisfy({ $0.isFinite && (0...1).contains($0) }) else { return nil }
        let active = levels.enumerated().filter { $0.element > 0.001 }.map { String($0.offset + 1) }
        return active.isEmpty ? "当前没有信号" : active.joined(separator: "、")
    }
}
