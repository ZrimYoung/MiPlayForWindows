import Foundation

let decoder = JSONDecoder()
let defaults = try decoder.decode(DesktopAudioSource.self, from: Data(#"{}"#.utf8))
precondition(defaults.captureMethod == .system && defaults.mode == "system" && defaults.outputDeviceId.isEmpty)
let oldSource = try decoder.decode(DesktopAudioSource.self, from: Data(#"{"mode":"system","outputDeviceId":"speaker"}"#.utf8))
precondition(oldSource.inputDeviceId.isEmpty && oldSource.outputDeviceId == "speaker" && oldSource.includeChildren)
let inputSource = try decoder.decode(DesktopAudioSource.self, from: Data(#"{"mode":"input","inputDeviceId":"BlackHole16ch_UID","outputDeviceId":"","includeChildren":true}"#.utf8))
precondition(inputSource.dictionary["inputDeviceId"] as? String == "BlackHole16ch_UID")
let roundtrip = try decoder.decode(DesktopAudioSource.self, from: JSONSerialization.data(withJSONObject: inputSource.dictionary))
precondition(roundtrip == inputSource)
precondition(inputSource.captureMethod == .driver)
var changed = inputSource
changed.captureMethod = .system
precondition(changed.mode == "system" && changed.inputDeviceId == inputSource.inputDeviceId)
changed.mode = "process"; changed.processId = 123
precondition(changed.captureMethod == .system)
changed.captureMethod = .system
precondition(changed.mode == "process" && changed.processId == 123)
changed.captureMethod = .driver
precondition(changed.dictionary["mode"] as? String == "input" && changed.inputDeviceId == inputSource.inputDeviceId)
let device = try decoder.decode(DesktopAudioSourceItem.self, from: Data(#"{"id":"BlackHole16ch_UID","displayName":"BlackHole 16ch","channels":16,"sampleRate":48000,"virtualDevice":true}"#.utf8))
precondition(device.channels == 16 && device.virtualDevice == true && device.inputLabel.contains("16 声道"))

let source = AudioCaptureFormat(sampleRate: 48000, channels: 16, bitsPerSample: 32, sampleType: "Float")
let delivered = AudioCaptureFormat(sampleRate: 48000, channels: 2, bitsPerSample: 16, sampleType: "SignedInteger")
var levels = Array(repeating: 0.0, count: 16)
levels[0] = 0.2; levels[1] = 0.5; levels[8] = 0.000001
var capture = AudioCaptureInfo(sourceFormat: source, deliveredFormat: delivered, capturedFrames: 1024,
    droppedFrames: 0, downmixPolicy: "FirstStereoPair", sourceChannelPeakLevels: levels)
precondition(capture.activeChannelsSummary == "1、2")
precondition(capture.sourceFormat.summary.contains("16 声道") && capture.deliveredFormat.summary.contains("2 声道"))
capture.sourceChannelPeakLevels = nil
precondition(capture.activeChannelsSummary == nil)
capture.sourceChannelPeakLevels = [0, 0]
precondition(capture.activeChannelsSummary == nil)
capture.sourceChannelPeakLevels = Array(repeating: 0, count: 16)
precondition(capture.activeChannelsSummary == "当前没有信号")
capture.sourceChannelPeakLevels = Array(repeating: .nan, count: 16)
precondition(capture.activeChannelsSummary == nil)
print("Audio input UI models: legacy decoding, exact device selection, 16ch capacity vs active channels, missing metrics PASS")
