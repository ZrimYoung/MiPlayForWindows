import SwiftUI

struct LocalOutputGroup: View {
    @ObservedObject var engine: EngineClient

    var body: some View {
        if !engine.snapshot.physicalOutputs.isEmpty {
            VStack(alignment: .leading, spacing: 8) {
                Text("本机音频设备").font(.system(size: 11, weight: .semibold))
                    .foregroundStyle(.secondary)
                if !engine.snapshot.supportsLocalOutputSelection {
                    Text(engine.snapshot.synchronizedPlayback
                         ? "选择「指定应用」或 BlackHole 输入后可播放"
                         : "开启多音箱同步投放后可使用本机输出")
                        .font(.caption).foregroundStyle(.secondary)
                }
                ForEach(engine.snapshot.physicalOutputs) { device in
                    LocalOutputRow(device: device, engine: engine)
                }
            }
        }
    }
}

private struct LocalOutputRow: View {
    let device: DesktopAudioSourceItem
    @ObservedObject var engine: EngineClient
    @State private var volume = 70.0
    @State private var changingVolume = false

    private var options: DesktopLocalOutput {
        engine.snapshot.localOutputs?.first { $0.id == device.id } ?? DesktopLocalOutput(deviceId: device.id)
    }
    private var selected: Bool { engine.snapshot.selectedLocalOutputIds?.contains(device.id) == true }
    private var active: Bool { engine.snapshot.activeLocalOutputIds?.contains(device.id) == true }
    private var networkClock: Bool { engine.snapshot.localFollowsNetworkClock == true }
    private var canSelect: Bool {
        engine.connected && (selected || (engine.snapshot.supportsLocalOutputSelection &&
            engine.snapshot.playbackPaused != true && engine.snapshot.playbackControlBusy != true))
    }
    private var status: String {
        if engine.snapshot.playbackPaused == true { return "已暂停" }
        if active { return networkClock ? "跟随音箱组" : "本机播放" }
        let status = engine.snapshot.localPlaybackStatus ?? ""
        return status.isEmpty ? "正在准备输出" : status
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Button { engine.send("selectLocal", id: device.id, value: !selected) } label: {
                HStack(spacing: 10) {
                    Image(systemName: "speaker.wave.2.fill").frame(width: 25)
                        .foregroundStyle(selected ? Color.accentColor : .secondary)
                    VStack(alignment: .leading, spacing: 3) {
                        Text(device.displayName).font(.system(size: 13, weight: .medium)).lineLimit(1)
                        if selected { Text(status).font(.caption).foregroundStyle(.secondary) }
                    }
                    Spacer(minLength: 4)
                    Image(systemName: selected ? "checkmark.circle.fill" : "circle")
                        .foregroundStyle(selected ? Color.accentColor : Color.secondary.opacity(0.4))
                }.contentShape(Rectangle())
            }.buttonStyle(.plain).disabled(!canSelect)
                .accessibilityLabel("\(selected ? "停止" : "播放到")\(device.displayName)")
            if selected {
                HStack(spacing: 8) {
                    Image(systemName: "speaker.wave.1").foregroundStyle(.secondary)
                    Slider(value: $volume, in: 0...100, step: 1, onEditingChanged: { editing in
                        changingVolume = editing
                        if !editing { engine.send("localVolume", id: device.id, value: Int(volume)) }
                    }).controlSize(.small).accessibilityLabel("\(device.displayName)音量")
                    Text("\(Int(volume))%").monospacedDigit().foregroundStyle(.secondary)
                        .frame(width: 36, alignment: .trailing)
                }.font(.system(size: 11)).disabled(!engine.connected)
                DelayEditor(delays: [networkClock ? options.delayMilliseconds : options.standaloneDelayMilliseconds ?? 100],
                            name: device.displayName, range: networkClock ? -500...500 : 30...2000,
                            enabled: engine.connected) { value in
                    engine.setLocalDelay(id: device.id, followingNetwork: networkClock, milliseconds: value)
                }.id(networkClock)
            }
        }
        .padding(12)
        .background(.quaternary.opacity(selected ? 0.4 : 0.2), in: RoundedRectangle(cornerRadius: 13))
        .onChange(of: options.volume, initial: true) { _, value in
            if !changingVolume { volume = Double(value) }
        }
    }
}
