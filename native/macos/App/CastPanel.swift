import SwiftUI
import AppKit

private let accent = Color(red: 0.20, green: 0.43, blue: 0.95)

private struct SmallGlass: ViewModifier {
    func body(content: Content) -> some View {
        if #available(macOS 26.0, *) {
            content.glassEffect(.regular.interactive(), in: .capsule)
        } else {
            content.background(.ultraThinMaterial, in: Capsule())
                .overlay(Capsule().strokeBorder(.white.opacity(0.25), lineWidth: 0.5))
        }
    }
}

struct CastPanel: View {
    @ObservedObject var engine: EngineClient
    @ObservedObject private var media: NowPlayingMonitor
    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var showsHistory = false
    init(engine: EngineClient) { self.engine = engine; self.media = engine.media }
    private var selectedCount: Int {
        engine.snapshot.speakers.filter(\.selected).count + (engine.snapshot.selectedLocalOutputIds?.count ?? 0)
    }
    private var speakerSections: SpeakerSections { SpeakerSections(engine.snapshot.speakers) }
    var body: some View {
        VStack(alignment: .leading, spacing: 22) {
            header
            nowPlaying
            localOutput
            VStack(spacing: 12) {
                HStack {
                    Text("播放到").font(.system(size: 12, weight: .semibold)).foregroundStyle(.secondary)
                    Spacer()
                    HStack(spacing: 5) {
                        Circle().fill(engine.connected ? Color.green : .gray).frame(width: 4, height: 4)
                        Text(engine.snapshot.speakers.filter(\.online).isEmpty ? "自动发现中" : "\(engine.snapshot.speakers.filter(\.online).count) 台在线")
                    }.font(.system(size: 10)).foregroundStyle(.secondary)
                    Button { engine.send("scan") } label: { Image(systemName: "arrow.clockwise").frame(width: 22, height: 22) }
                        .buttonStyle(.plain).foregroundStyle(.secondary).help(engine.snapshot.discoveryMessage)
                        .accessibilityLabel("重新扫描音箱").disabled(!engine.connected || engine.snapshot.scanning)
                }.padding(.horizontal, 3)
                CastRouteControls(engine: engine)
                ScrollView {
                    LazyVStack(spacing: 10) {
                        if speakerSections.available.isEmpty && engine.snapshot.physicalOutputs.isEmpty { emptyState }
                        if !speakerSections.available.isEmpty && !engine.snapshot.physicalOutputs.isEmpty {
                            Text("在线音箱").font(.system(size: 11, weight: .semibold))
                                .foregroundStyle(.secondary).frame(maxWidth: .infinity, alignment: .leading)
                        }
                        ForEach(speakerSections.available) { section in
                            speakerRow(section)
                        }
                        LocalOutputGroup(engine: engine)
                        if !speakerSections.history.isEmpty {
                            SpeakerHistory(isExpanded: $showsHistory, count: speakerSections.history.count) {
                                ForEach(speakerSections.history) { section in
                                    speakerRow(section)
                                }
                            }
                        }
                    }.padding(2)
                }.scrollIndicators(.hidden)
            }
            if !engine.error.isEmpty {
                HStack(alignment: .top, spacing: 8) {
                    Image(systemName: "exclamationmark.circle.fill")
                    Text(engine.error).font(.system(size: 11)).textSelection(.enabled)
                    Spacer(minLength: 0)
                    Button { engine.error = "" } label: { Image(systemName: "xmark") }.buttonStyle(.plain).accessibilityLabel("关闭提示")
                }.foregroundStyle(.red).padding(10).background(.regularMaterial, in: RoundedRectangle(cornerRadius: 10))
            }
            LiveDiagnosticsPanel(engine: engine)
            footer
        }
        .padding(.horizontal, 24).padding(.top, 20).padding(.bottom, 18)
        .frame(minWidth: 420, maxWidth: .infinity, minHeight: 610, maxHeight: .infinity)
        .background(PlaybackBackground(media: engine.media)).tint(accent)
        .animation(reduceMotion ? nil : .smooth(duration: 0.25), value: selectedCount)
    }
    @ViewBuilder private func speakerRow(_ section: SpeakerSection) -> some View {
        if let card = section.cards.first {
            if card.groupId?.isEmpty == false {
                CompactSpeakerRow(cards: section.cards, engine: engine, showsDelay: true)
            } else {
                SpeakerRow(card: card, engine: engine)
            }
        }
    }
    private var header: some View {
        HStack(alignment: .center, spacing: 10) {
            Image(systemName: "airplay.audio").font(.system(size: 21, weight: .medium)).foregroundStyle(accent)
            Text("MiPlay").font(.system(size: 23, weight: .semibold, design: .rounded)).tracking(-0.6)
            Spacer()
            if selectedCount > 0 {
                Button { engine.stopAll() } label: {
                    HStack(spacing: 6) { Image(systemName: "stop.fill").font(.system(size: 9)).foregroundStyle(scheme == .dark ? Color.white : Color.black); Text("停止全部").font(.system(size: 11, weight: .medium)) }
                        .padding(.horizontal, 13).padding(.vertical, 9).modifier(SmallGlass())
                }.buttonStyle(.plain).foregroundStyle(scheme == .dark ? Color.white : Color.primary)
            }
            SettingsMenuButton(engine: engine).frame(width: 33, height: 33)
                .modifier(SmallGlass()).help("更多设置")
        }
    }
    private var nowPlaying: some View { SystemMediaCard(media: media, fallbackSubtitle: engine.snapshot.captureDescription) }
    private var localOutput: some View {
        let driverMode = engine.snapshot.audioSource?.mode == "input"
        let processMode = engine.snapshot.audioSource?.mode == "process"
        let managesDirectSound = processMode && engine.snapshot.followsLocalPlayback
        let directSoundOff = engine.snapshot.muteLocalOutput || managesDirectSound
        let outputLabel = processMode ? "本机直接出声" : "本机同时出声"
        return HStack(spacing: 12) {
            Image(systemName: driverMode ? "waveform.path" : directSoundOff ? "speaker.slash" : "laptopcomputer")
                .font(.system(size: 18, weight: .regular)).foregroundStyle(.secondary).frame(width: 26)
            VStack(alignment: .leading, spacing: 4) {
                Text(driverMode ? "驱动模式" : outputLabel).font(.system(size: 12, weight: .medium))
                Text(localPlaybackSummary)
                    .font(.system(size: 10)).foregroundStyle(.secondary)
            }
            Spacer(minLength: 0)
            if !driverMode {
                Toggle(outputLabel, isOn: Binding(get: { !directSoundOff }, set: { engine.send("mute", value: !$0) }))
                    .labelsHidden().toggleStyle(.switch).controlSize(.small)
                    .disabled(!engine.connected || !engine.snapshot.supportsLocalMute || managesDirectSound)
                    .help("实验功能：系统采集期间静音本机，停止全部投放后恢复。")
            }
        }.padding(.horizontal, 15).padding(.vertical, 13)
            .background(.quaternary.opacity(0.35), in: RoundedRectangle(cornerRadius: 15))
            .overlay(RoundedRectangle(cornerRadius: 15).strokeBorder(.primary.opacity(0.04), lineWidth: 0.5))
    }
    private var localPlaybackSummary: String {
        if engine.snapshot.followsLocalPlayback {
            let status = engine.snapshot.localPlaybackStatus ?? ""
            return status.isEmpty ? "本机输出将在投放时跟随音箱组" : status
        }
        if engine.snapshot.audioSource?.mode == "input" { return "本机播放由系统音频路由决定" }
        if engine.snapshot.audioSource?.mode == "process" {
            return engine.snapshot.muteLocalOutput ? "已静音所选应用的直接声音 · 停止后恢复" : "关闭后，所选应用可使用本机同步输出"
        }
        return engine.snapshot.muteLocalOutput ? "仅音箱播放 · 停止后恢复本机" : "关闭可尝试静音本机，仅在音箱播放"
    }
    private var emptyState: some View {
        VStack(spacing: 12) {
            Image(systemName: "hifispeaker.2").font(.system(size: 30, weight: .ultraLight)).foregroundStyle(.secondary)
            Text("正在寻找附近音箱").font(.system(size: 14, weight: .medium))
            Text("让音箱和 Mac 连接同一网络。\n发现后自动显示，支持同时选择多台。")
                .font(.system(size: 11)).foregroundStyle(.secondary).multilineTextAlignment(.center).lineSpacing(4)
        }.frame(maxWidth: .infinity).padding(.vertical, 35)
    }
    private var footer: some View {
        HStack(spacing: 5) {
            Image(systemName: "menubar.rectangle").font(.system(size: 10))
            Text("关闭窗口后，可在菜单栏继续控制").font(.system(size: 10))
            Spacer()
            if media.enabled && media.item == nil {
                Image(systemName: "music.note").help("尝试读取系统媒体信息；无可用信息时显示系统音频。")
            }
        }.foregroundStyle(.tertiary)
    }
}

struct SpeakerSection: Identifiable {
    let id: String
    var cards: [SpeakerCard]
    static func group(_ cards: [SpeakerCard]) -> [SpeakerSection] {
        var sections: [SpeakerSection] = []
        for card in cards {
            let group = card.groupId ?? ""
            let id = group.isEmpty ? "device:\(card.id)" : "group:\(group)"
            if let index = sections.firstIndex(where: { $0.id == id }) { sections[index].cards.append(card) }
            else { sections.append(SpeakerSection(id: id, cards: [card])) }
        }
        return sections
    }
}

struct SpeakerSections {
    private(set) var available: [SpeakerSection] = []
    private(set) var history: [SpeakerSection] = []

    init(_ cards: [SpeakerCard]) {
        for section in SpeakerSection.group(cards) {
            if section.cards.contains(where: { $0.online || $0.selected }) {
                available.append(section)
            } else {
                history.append(section)
            }
        }
    }
}

struct SpeakerHistory<Rows: View>: View {
    @Binding var isExpanded: Bool
    let count: Int
    @ViewBuilder let rows: () -> Rows

    var body: some View {
        DisclosureGroup(isExpanded: $isExpanded) {
            VStack(spacing: 6, content: rows).padding(.top, 6)
        } label: {
            HStack(spacing: 6) {
                Label("历史设备", systemImage: "clock")
                    .font(.system(size: 11, weight: .medium))
                Text("\(count)").font(.caption).monospacedDigit()
            }
        }
        .foregroundStyle(.secondary)
        .padding(.horizontal, 8).padding(.vertical, 7)
    }
}

private struct SpeakerRow: View {
    let card: SpeakerCard
    @ObservedObject var engine: EngineClient
    @Environment(\.colorScheme) private var scheme
    @State private var volume = 30.0
    @State private var draggingVolume = false
    @State private var hovering = false
    private var joiningBlocked: Bool {
        !card.selected && (engine.snapshot.playbackPaused == true || engine.snapshot.playbackControlBusy == true)
    }
    private var status: String {
        if card.isLocalReceiver == true && !card.selected { return "本机接收器 · 请使用设置中的本机同步输出" }
        if !card.online && !card.selected { return "离线 · 保留上次设置" }
        if card.state == "Idle" { return "点选加入投放" }
        if card.state == "Paused" { return "已暂停投放" }
        if card.state == "Casting" { return card.message.isEmpty ? "正在投放" : card.message }
        return card.message
    }
    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Button { engine.send("select", id: card.id, value: !card.selected) } label: {
                HStack(spacing: 12) {
                    Image(systemName: card.isLocalReceiver == true ? "laptopcomputer" : "hifispeaker.fill").font(.system(size: 21, weight: .regular))
                        .foregroundStyle(card.selected ? accent : Color.secondary)
                        .frame(width: 38, height: 42)
                        .background(card.selected ? accent.opacity(0.08) : Color.primary.opacity(0.035), in: RoundedRectangle(cornerRadius: 11))
                    VStack(alignment: .leading, spacing: 4) {
                        Text(card.name).font(.system(size: 13, weight: .semibold)).lineLimit(2).multilineTextAlignment(.leading)
                        if card.isDlna {
                            Text("DLNA · 独立传输").font(.system(size: 9, weight: .medium)).foregroundStyle(.secondary)
                        } else if (card.channelRoute ?? "Stereo") != "Stereo" {
                            Text(card.channelRoute == "LeftAsMono" ? "仅左声道" : "仅右声道")
                                .font(.system(size: 9, weight: .medium)).foregroundStyle(accent)
                        }
                        if let group = card.groupId, !group.isEmpty {
                            Text(card.channel == "left" ? "左声道" : card.channel == "right" ? "右声道" : "组合成员")
                                .font(.system(size: 9, weight: .medium)).foregroundStyle(accent)
                        }
                        HStack(spacing: 5) {
                            if card.isConnecting { ProgressView().controlSize(.mini) }
                            Text(status).font(.system(size: 10)).foregroundStyle(card.state == "Error" ? Color.red : Color.secondary)
                                .lineLimit(2).multilineTextAlignment(.leading)
                        }
                    }
                    Spacer(minLength: 4)
                    if card.isLocalReceiver != true || card.selected {
                        Image(systemName: card.selected ? (card.isActive ? "checkmark.circle.fill" : "minus.circle.fill") : "circle")
                            .font(.system(size: 21, weight: .regular)).foregroundStyle(card.selected ? accent : .primary.opacity(0.16))
                    }
                }.contentShape(Rectangle())
            }
            .buttonStyle(.plain).disabled(!engine.connected || (!card.selected && (!card.online || card.isLocalReceiver == true)) || joiningBlocked)
            .accessibilityLabel("\(card.selected ? "停止投放到" : "投放到")\(card.name)")
            .help(joiningBlocked ? "请先继续投放，再加入音箱。" : "\(card.name)：\(status)")
            if card.selected {
                HStack(spacing: 10) {
                    Image(systemName: "speaker.wave.1.fill").font(.system(size: 10)).foregroundStyle(.secondary)
                    Slider(value: $volume, in: 0...100, onEditingChanged: { editing in
                        draggingVolume = editing
                        if !editing { engine.send("volume", id: card.id, value: Int(volume.rounded())) }
                    }).controlSize(.small).accessibilityLabel("\(card.name)音量")
                        .disabled(!engine.connected || !card.isActive)
                    Text(card.volume == nil && !draggingVolume ? "—" : "\(Int(volume))%")
                        .font(.system(size: 10, weight: .medium)).monospacedDigit().foregroundStyle(.secondary).frame(width: 32, alignment: .trailing)
                }
                if !card.isDlna {
                    RouteDelay(cards: [card], engine: engine)
                }
            }
        }
        .padding(15)
        .background {
            RoundedRectangle(cornerRadius: 18).fill(card.selected ? AnyShapeStyle(Color.white.opacity(scheme == .dark ? 0.075 : 0.65)) : AnyShapeStyle(.quaternary.opacity(hovering ? 0.4 : 0.16)))
        }
        .overlay(RoundedRectangle(cornerRadius: 18).strokeBorder(card.selected ? accent.opacity(scheme == .dark ? 0.27 : 0.19) : .primary.opacity(0.055), lineWidth: 0.75))
        .shadow(color: .black.opacity(card.selected ? (scheme == .dark ? 0.12 : 0.035) : 0), radius: 10, x: 0, y: 4)
        .onHover { hovering = $0 }
        .onAppear { volume = Double(card.volume ?? 30) }
        .onChange(of: card.volume) { _, value in if !draggingVolume, let value { volume = Double(value) } }

    }

}


private struct LiveDiagnosticsPanel: View {
    @ObservedObject var engine: EngineClient
    @State private var expanded = CommandLine.arguments.contains("--diagnostics-fixture")
    private var cards: [SpeakerCard] { engine.snapshot.speakers.filter { $0.diagnostics != nil } }
    var body: some View {
        if !cards.isEmpty {
            DisclosureGroup("实时诊断", isExpanded: $expanded) {
                ScrollView {
                    VStack(alignment: .leading, spacing: 12) {
                        Text("缓冲量与接收端上报延迟均非实测声学总延迟。会话时长包含暂停及重连时间。")
                            .font(.system(size: 10)).foregroundStyle(.secondary)
                        ForEach(cards) { card in
                            if let d = card.diagnostics {
                                VStack(alignment: .leading, spacing: 5) {
                                    Text("\(card.name) · \(card.isDlna ? "DLNA" : "MiPlay")")
                                        .font(.system(size: 11, weight: .medium))
                                    Text("\(d.transportStateDescription) · 会话 \(d.durationDescription)")
                                    if !card.isDlna {
                                        Text("接收端 \(d.receiverPlaybackDescription) · 上报延迟 \(d.receiverLatencyDescription)")
                                        Text("接收 RTP \(d.receiverReportedRtpPacketCount.map(String.init) ?? "—") 包 · 接收码率 \(d.receiverBitrateDescription)")
                                    }
                                    Text("缓冲 \(d.bufferedMilliseconds) ms · 欠载 \(d.underruns) · 溢出 \(d.overruns)")
                                    Text("编码排队 \(d.encoderPendingInputFrames) 帧 · 待发送 \(d.encoderBufferedAccessUnits) 帧")
                                    Text(String(format: "最大发送间隔 %.1f ms · 设备发送时间差 %.1f ms", d.maximumMediaSendGapMilliseconds, d.maximumInterReceiverSendSkewMilliseconds))
                                    Text("已发送 \(d.wireBytes / 1024) KB · 音频帧 \(d.accessUnits)")
                                }.font(.system(size: 10)).monospacedDigit().textSelection(.enabled)
                            }
                        }
                    }.frame(maxWidth: .infinity, alignment: .leading).padding(.top, 8)
                }.frame(maxHeight: 150)
            }.font(.system(size: 11)).foregroundStyle(.secondary)
        }
    }
}
